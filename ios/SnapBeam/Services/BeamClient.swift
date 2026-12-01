import Foundation
import UIKit
import Network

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
/// - Instant cached-IP /ping reconnect (<50ms) on launch
/// - Automatic failover to DiscoveryService (mDNS + UDP Broadcast)
/// - Persistent WebSocket for live PC presence
/// - Fast keep-alive HTTP POST /upload for raw binary JPEG transfer (zero disk persistence!)
@MainActor
final class BeamClient: ObservableObject {
    @Published private(set) var state: ConnectionState = .searching
    @Published private(set) var uploadFeedback: UploadFeedback = .idle
    @Published private(set) var lastSentThumbnail: UIImage?
    @Published private(set) var sentCountThisSession: Int = 0

    let discovery = DiscoveryService()

    private let cachedHostKey = "SnapBeam.LastConnectedHost.v1"
    private let urlSession: URLSession
    private var webSocketTask: URLSessionWebSocketTask?
    private var heartbeatTimer: Timer?
    private var pathMonitor: NWPathMonitor?
    private var inFlightUploads = 0
    private var feedbackResetTask: Task<Void, Never>?
    private var isAttemptingConnect = false

    init() {
        let config = URLSessionConfiguration.default
        config.timeoutIntervalForRequest = 10
        config.timeoutIntervalForResource = 25
        config.waitsForConnectivity = false
        config.httpMaximumConnectionsPerHost = 4
        // Never use system HTTP proxy for direct LAN connections
        config.connectionProxyDictionary = [:]
        self.urlSession = URLSession(configuration: config)

        discovery.onHostDiscovered = { [weak self] host in
            Task { @MainActor [weak self] in
                guard let self else { return }
                if case .connected = self.state {
                    return
                }
                await self.connect(to: host)
            }
        }

        setupNetworkMonitor()
    }

    func start() {
        // 1) Fire instant cached-IP reconnect immediately at t=0ms
        if let cached = loadCachedHost() {
            Task { [weak self] in
                await self?.tryFastReconnect(cached)
            }
        }
        // 2) Simultaneously run dual LAN discovery (mDNS + UDP broadcast)
        discovery.start()
    }

    func handleBecomeActive() {
        if case .connected(let host) = state {
            Task { [weak self] in
                guard let self else { return }
                let alive = await self.pingHost(host, timeout: 1.0)
                if !alive {
                    self.disconnectAndSearch()
                }
            }
        } else {
            start()
        }
    }

    func handleEnterBackground() {
        // Clear volatile in-RAM preview thumbnail on background for strict privacy
        lastSentThumbnail = nil
    }

    private func setupNetworkMonitor() {
        let monitor = NWPathMonitor()
        monitor.pathUpdateHandler = { [weak self] path in
            if path.status == .satisfied {
                Task { @MainActor [weak self] in
                    guard let self else { return }
                    if case .searching = self.state {
                        self.discovery.sendUdpProbeBurst()
                        if let cached = self.loadCachedHost() {
                            await self.tryFastReconnect(cached)
                        }
                    }
                }
            }
        }
        monitor.start(queue: DispatchQueue.global(qos: .utility))
        pathMonitor = monitor
    }

    private func tryFastReconnect(_ host: DiscoveredHost) async {
        guard !isAttemptingConnect else { return }
        if case .connected = state { return }

        state = .connecting(host.name)
        if await pingHost(host, timeout: 0.9) {
            await connect(to: host)
        } else if case .connecting = state {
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
        // Expected: snapbeam://192.168.1.10:45821?name=Desktop-PC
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
        if case .connected(let current) = state, current.ip == host.ip && current.port == host.port {
            return
        }
        guard !isAttemptingConnect else { return }
        isAttemptingConnect = true
        defer { isAttemptingConnect = false }

        closeSocketOnly()
        state = .connecting(host.name)

        guard let verified = await pingAndFetchHostInfo(host, timeout: 1.5),
              let wsURL = verified.wsURL else {
            state = .searching
            return
        }

        let ws = urlSession.webSocketTask(with: wsURL)
        webSocketTask = ws
        ws.resume()

        saveCachedHost(verified)
        state = .connected(verified)
        startHeartbeat()
        listenWebSocket(ws, expectedHost: verified)

        // Send friendly hello with actual device name
        let helloPayload: [String: String] = ["type": "hello", "device": UIDevice.current.name]
        if let data = try? JSONSerialization.data(withJSONObject: helloPayload),
           let str = String(data: data, encoding: .utf8) {
            try? await ws.send(.string(str))
        }
    }

    func disconnectAndSearch() {
        closeSocketOnly()
        state = .searching
        discovery.start()
        discovery.sendUdpProbeBurst()
    }

    // MARK: - Instant Photo Upload (Memory Only, Never Saved on iPhone)

    func sendPhoto(jpegData: Data, previewImage: UIImage?) {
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

        Task { [weak self] in
            guard let self else { return }
            do {
                let (_, response) = try await self.urlSession.data(for: req)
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

        do {
            let (data, resp) = try await urlSession.data(for: req)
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

    private func listenWebSocket(_ ws: URLSessionWebSocketTask, expectedHost: DiscoveredHost) {
        ws.receive { [weak self] result in
            Task { @MainActor [weak self] in
                guard let self, self.webSocketTask === ws else { return }
                switch result {
                case .success:
                    self.listenWebSocket(ws, expectedHost: expectedHost)
                case .failure:
                    if case .connected(let current) = self.state, current.id == expectedHost.id {
                        self.disconnectAndSearch()
                    }
                }
            }
        }
    }

    private func startHeartbeat() {
        heartbeatTimer?.invalidate()
        heartbeatTimer = Timer.scheduledTimer(withTimeInterval: 4.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self, let ws = self.webSocketTask else { return }
                ws.send(.string("{\"type\":\"ping\"}")) { [weak self] err in
                    if err != nil {
                        Task { @MainActor [weak self] in
                            self?.disconnectAndSearch()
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
