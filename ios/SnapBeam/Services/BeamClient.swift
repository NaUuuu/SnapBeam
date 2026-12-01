import Foundation
import UIKit
import Network
import Darwin

enum ConnectionState: Equatable {
    case searching
    case connecting(String)
    case connected(DiscoveredHost)
}

enum UploadFeedback: Equatable {
    case idle
    case uploading(Int)
    case sent(String)
    case failed(String)
}

/// Handles ultra-fast connection to Windows SnapBeam:
/// - Instant cached-IP /ping reconnect (<50ms) on launch & foreground resume
/// - Cleanly releases all sockets, timers, and monitors on background to avoid iOS suspension crashes
/// - Persistent WebSocket for live PC presence + fast HTTP POST /upload (memory only, never saved on iPhone)
@MainActor
final class BeamClient: ObservableObject {
    @Published private(set) var state: ConnectionState = .searching
    @Published private(set) var uploadFeedback: UploadFeedback = .idle
    @Published private(set) var lastSentThumbnail: UIImage?
    @Published private(set) var sentCountThisSession: Int = 0

    let discovery = DiscoveryService()

    private let cachedHostKey = "SnapBeam.LastConnectedHost.v1"
    private var urlSession: URLSession
    private var webSocketTask: URLSessionWebSocketTask?
    private var heartbeatTimer: Timer?
    private var pathMonitor: NWPathMonitor?
    private var inFlightUploads = 0
    private var feedbackResetTask: Task<Void, Never>?
    private var isAttemptingConnect = false
    private var isForeground = false
    private var lifecycleGeneration: UInt64 = 0

    init() {
        signal(SIGPIPE, SIG_IGN)
        self.urlSession = Self.makeSession()

        discovery.onHostDiscovered = { [weak self] host in
            Task { @MainActor [weak self] in
                guard let self, self.isForeground else { return }
                if case .connected = self.state {
                    return
                }
                await self.connect(to: host)
            }
        }
    }

    private static func makeSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 10
        config.timeoutIntervalForResource = 25
        config.waitsForConnectivity = false
        config.httpMaximumConnectionsPerHost = 4
        config.connectionProxyDictionary = [:]
        return URLSession(configuration: config)
    }

    func start() {
        isForeground = true
        lifecycleGeneration &+= 1
        let gen = lifecycleGeneration

        startNetworkMonitor()

        // 1) Fire instant cached-IP reconnect immediately at t=0ms
        if let cached = loadCachedHost() {
            Task { [weak self] in
                await self?.tryFastReconnect(cached, expectedGen: gen)
            }
        }
        // 2) Simultaneously run dual LAN discovery (mDNS + UDP broadcast)
        discovery.start()
    }

    func handleBecomeActive() {
        guard !isForeground else { return }
        // Recreate a clean URLSession after background suspension so no revoked sockets are reused
        urlSession.invalidateAndCancel()
        urlSession = Self.makeSession()
        isAttemptingConnect = false
        state = .searching
        start()
    }

    func handleEnterBackground() {
        isForeground = false
        lifecycleGeneration &+= 1
        isAttemptingConnect = false

        // Tear down ALL sockets, timers, and monitors cleanly before iOS suspends the app
        feedbackResetTask?.cancel()
        feedbackResetTask = nil
        closeSocketOnly()
        discovery.stop()
        stopNetworkMonitor()
        urlSession.invalidateAndCancel()
        urlSession = Self.makeSession()

        // Clear volatile in-RAM preview thumbnail on background for strict privacy
        lastSentThumbnail = nil
        inFlightUploads = 0
        uploadFeedback = .idle
        state = .searching
    }

    private func startNetworkMonitor() {
        stopNetworkMonitor()
        let monitor = NWPathMonitor()
        let expectedGen = lifecycleGeneration
        monitor.pathUpdateHandler = { [weak self] path in
            guard path.status == .satisfied else { return }
            Task { @MainActor [weak self] in
                guard let self, self.isForeground, self.lifecycleGeneration == expectedGen else { return }
                if case .searching = self.state {
                    self.discovery.sendUdpProbeBurst()
                    if let cached = self.loadCachedHost() {
                        await self.tryFastReconnect(cached, expectedGen: expectedGen)
                    }
                }
            }
        }
        monitor.start(queue: DispatchQueue.global(qos: .utility))
        pathMonitor = monitor
    }

    private func stopNetworkMonitor() {
        pathMonitor?.cancel()
        pathMonitor = nil
    }

    private func tryFastReconnect(_ host: DiscoveredHost, expectedGen: UInt64) async {
        guard isForeground, lifecycleGeneration == expectedGen, !isAttemptingConnect else { return }
        if case .connected = state { return }

        state = .connecting(host.name)
        if await pingHost(host, timeout: 0.9) {
            guard isForeground, lifecycleGeneration == expectedGen else { return }
            await connect(to: host)
        } else if isForeground, lifecycleGeneration == expectedGen, case .connecting = state {
            state = .searching
            discovery.sendUdpProbeBurst()
        }
    }

    func connectManually(ip: String, port: Int, name: String? = nil) async -> Bool {
        let trimmedIp = ip.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedIp.isEmpty, port > 0 && port <= 65535 else { return false }

        let candidate = DiscoveredHost(
            id: "\(trimmedIp):\(port)",
            name: (name?.isEmpty == false) ? name! : trimmedIp,
            ip: trimmedIp,
            port: port,
            lastSeen: Date()
        )
        if let verified = await pingAndFetchHostInfo(candidate, timeout: 2.5) {
            await connect(to: verified)
            return true
        }
        return false
    }

    func connectFromQrPayload(_ payload: String) async -> Bool {
        guard let url = URL(string: payload),
              url.scheme?.lowercased() == "snapbeam",
              let ip = url.host,
              let port = url.port else {
            return false
        }
        let comps = URLComponents(url: url, resolvingAgainstBaseURL: false)
        let name = comps?.queryItems?.first(where: { $0.name == "name" })?.value
        return await connectManually(ip: ip, port: port, name: name)
    }

    func connect(to host: DiscoveredHost) async {
        guard isForeground else { return }
        if case .connected(let current) = state, current.ip == host.ip && current.port == host.port {
            return
        }
        guard !isAttemptingConnect else { return }
        isAttemptingConnect = true
        let expectedGen = lifecycleGeneration
        defer { isAttemptingConnect = false }

        closeSocketOnly()
        state = .connecting(host.name)

        guard let verified = await pingAndFetchHostInfo(host, timeout: 1.5),
              isForeground,
              lifecycleGeneration == expectedGen,
              let wsURL = verified.wsURL else {
            if isForeground && lifecycleGeneration == expectedGen {
                state = .searching
            }
            return
        }

        let ws = urlSession.webSocketTask(with: wsURL)
        webSocketTask = ws
        ws.resume()

        saveCachedHost(verified)
        state = .connected(verified)
        startHeartbeat(expectedGen: expectedGen)
        listenWebSocket(ws, expectedHost: verified, expectedGen: expectedGen)

        let helloPayload: [String: String] = ["type": "hello", "device": UIDevice.current.name]
        if let data = try? JSONSerialization.data(withJSONObject: helloPayload),
           let str = String(data: data, encoding: .utf8) {
            try? await ws.send(.string(str))
        }
    }

    func disconnectAndSearch() {
        closeSocketOnly()
        state = .searching
        guard isForeground else { return }
        discovery.start()
        discovery.sendUdpProbeBurst()
    }

    // MARK: - Instant Photo Upload (Memory Only, Never Saved on iPhone)

    func sendPhoto(jpegData: Data, previewImage: UIImage?) {
        guard isForeground else { return }
        guard case .connected(let host) = state,
              let base = host.httpBaseURL else {
            showTransientFeedback(.failed("尚未连接到电脑，请检查同一 Wi-Fi"))
            discovery.sendUdpProbeBurst()
            return
        }

        if let previewImage {
            lastSentThumbnail = previewImage
        }

        inFlightUploads += 1
        uploadFeedback = .uploading(inFlightUploads)

        let uploadURL = base.appendingPathComponent("upload")
        var req = URLRequest(url: uploadURL)
        req.httpMethod = "POST"
        req.timeoutInterval = 15
        req.setValue("image/jpeg", forHTTPHeaderField: "Content-Type")
        let encodedDev = UIDevice.current.name.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? "iPhone"
        req.setValue(encodedDev, forHTTPHeaderField: "X-SnapBeam-Device")
        req.httpBody = jpegData

        let expectedGen = lifecycleGeneration
        let session = urlSession

        Task { [weak self] in
            guard let self else { return }
            do {
                let (_, response) = try await session.data(for: req)
                guard self.isForeground, self.lifecycleGeneration == expectedGen else { return }
                self.inFlightUploads = max(0, self.inFlightUploads - 1)
                if let http = response as? HTTPURLResponse, (200...299).contains(http.statusCode) {
                    self.sentCountThisSession += 1
                    let haptic = UINotificationFeedbackGenerator()
                    haptic.notificationOccurred(.success)
                    if self.inFlightUploads == 0 {
                        self.showTransientFeedback(.sent("已发送到 \(host.name)"))
                    } else {
                        self.uploadFeedback = .uploading(self.inFlightUploads)
                    }
                } else {
                    self.showTransientFeedback(.failed("电脑接收失败"))
                }
            } catch {
                guard self.isForeground, self.lifecycleGeneration == expectedGen else { return }
                self.inFlightUploads = max(0, self.inFlightUploads - 1)
                self.showTransientFeedback(.failed("连接中断，正在重连..."))
                self.disconnectAndSearch()
            }
        }
    }

    private func showTransientFeedback(_ fb: UploadFeedback) {
        uploadFeedback = fb
        feedbackResetTask?.cancel()
        feedbackResetTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 2_200_000_000)
            guard !Task.isCancelled else { return }
            if self?.inFlightUploads == 0 {
                self?.uploadFeedback = .idle
            }
        }
    }

    // MARK: - Ping & WebSocket Internals

    private struct PingResponse: Decodable {
        let ok: Bool?
        let id: String?
        let name: String?
        let port: Int?
    }

    private func pingHost(_ host: DiscoveredHost, timeout: TimeInterval) async -> Bool {
        return await pingAndFetchHostInfo(host, timeout: timeout) != nil
    }

    private func pingAndFetchHostInfo(_ host: DiscoveredHost, timeout: TimeInterval) async -> DiscoveredHost? {
        guard let url = host.httpBaseURL?.appendingPathComponent("ping") else { return nil }
        var req = URLRequest(url: url)
        req.timeoutInterval = timeout
        req.cachePolicy = .reloadIgnoringLocalAndRemoteCacheData

        let session = urlSession
        do {
            let (data, resp) = try await session.data(for: req)
            guard let http = resp as? HTTPURLResponse, http.statusCode == 200 else { return nil }
            let info = try? JSONDecoder().decode(PingResponse.self, from: data)
            return DiscoveredHost(
                id: info?.id ?? host.id,
                name: info?.name ?? host.name,
                ip: host.ip,
                port: info?.port ?? host.port,
                lastSeen: Date()
            )
        } catch {
            return nil
        }
    }

    private func listenWebSocket(_ ws: URLSessionWebSocketTask, expectedHost: DiscoveredHost, expectedGen: UInt64) {
        ws.receive { [weak self] result in
            Task { @MainActor [weak self] in
                guard let self,
                      self.isForeground,
                      self.lifecycleGeneration == expectedGen,
                      self.webSocketTask === ws else { return }
                switch result {
                case .success:
                    self.listenWebSocket(ws, expectedHost: expectedHost, expectedGen: expectedGen)
                case .failure:
                    if case .connected(let current) = self.state, current.id == expectedHost.id {
                        self.disconnectAndSearch()
                    }
                }
            }
        }
    }

    private func startHeartbeat(expectedGen: UInt64) {
        heartbeatTimer?.invalidate()
        heartbeatTimer = Timer.scheduledTimer(withTimeInterval: 4.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self,
                      self.isForeground,
                      self.lifecycleGeneration == expectedGen,
                      let ws = self.webSocketTask else { return }
                ws.send(.string("{\"type\":\"ping\"}")) { [weak self] err in
                    if err != nil {
                        Task { @MainActor [weak self] in
                            guard let self, self.isForeground, self.lifecycleGeneration == expectedGen else { return }
                            self.disconnectAndSearch()
                        }
                    }
                }
            }
        }
    }

    private func closeSocketOnly() {
        heartbeatTimer?.invalidate()
        heartbeatTimer = nil
        webSocketTask?.cancel(with: .goingAway, reason: nil)
        webSocketTask = nil
    }

    private func saveCachedHost(_ host: DiscoveredHost) {
        if let data = try? JSONEncoder().encode(host) {
            UserDefaults.standard.set(data, forKey: cachedHostKey)
        }
    }

    private func loadCachedHost() -> DiscoveredHost? {
        guard let data = UserDefaults.standard.data(forKey: cachedHostKey) else { return nil }
        return try? JSONDecoder().decode(DiscoveredHost.self, from: data)
    }
}
