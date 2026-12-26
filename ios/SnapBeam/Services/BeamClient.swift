import Foundation
import UIKit
import Network
import BackgroundTasks
import Darwin

enum ConnectionState: Equatable {
    case searching
    case connecting(String)
    case connected(DiscoveredHost)
}

enum UploadFeedback: Equatable {
    case idle
    case uploading(Int)
    case queued(Int)
    case sent(String)
    case failed(String)
}

/// Coordinates out-of-process iOS background URLSession uploads so queued photos can finish
/// transmitting even after the user switches apps or locks the screen, then auto-deletes them.
final class BackgroundUploadDelegate: NSObject, URLSessionTaskDelegate, URLSessionDelegate {
    var onUploadSucceeded: ((String) -> Void)?
    var onUploadFailed: ((String) -> Void)?
    var backgroundSessionCompletionHandler: (() -> Void)?

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        guard let itemId = task.taskDescription, !itemId.isEmpty else { return }
        if error == nil,
           let http = task.response as? HTTPURLResponse,
           (200...299).contains(http.statusCode) {
            // Immediately delete local temp file once Windows confirms receipt
            PendingUploadStore.shared.remove(id: itemId)
            DispatchQueue.main.async { [weak self] in
                self?.onUploadSucceeded?(itemId)
            }
        } else {
            DispatchQueue.main.async { [weak self] in
                self?.onUploadFailed?(itemId)
            }
        }
    }

    func urlSessionDidFinishEvents(forBackgroundURLSession session: URLSession) {
        DispatchQueue.main.async { [weak self] in
            self?.backgroundSessionCompletionHandler?()
            self?.backgroundSessionCompletionHandler = nil
        }
    }
}

/// Ultra-low-latency LAN bridge to Windows SnapBeam:
/// - Single-RTT cached-IP /ping reconnect at t=0ms with pre-warmed HTTP Keep-Alive TCP socket
/// - Instant shoot-and-send: never blocks shutter; online shots stream straight from RAM (zero disk save)
/// - Automatic offline temp queue: when disconnected or off-LAN, saves temporarily in app sandbox,
///   auto-uploads in FIFO order the moment PC connects, and immediately deletes each local temp file
/// - Best-effort background completion: beginBackgroundTask grace window + background URLSession + BGProcessingTask
@MainActor
final class BeamClient: ObservableObject {
    static let shared = BeamClient()
    static let bgSessionIdentifier = "com.nauuuu.snapbeam.bg-upload"
    static let bgSyncTaskIdentifier = "com.nauuuu.snapbeam.upload-sync"

    @Published private(set) var state: ConnectionState = .searching
    @Published private(set) var uploadFeedback: UploadFeedback = .idle
    @Published private(set) var lastSentThumbnail: UIImage?
    @Published private(set) var sentCountThisSession: Int = 0
    @Published private(set) var pendingCount: Int = 0
    @Published private(set) var isDrainingQueue: Bool = false

    let discovery = DiscoveryService()
    let pendingStore = PendingUploadStore.shared
    let bgUploadDelegate = BackgroundUploadDelegate()

    private let cachedHostKey = "SnapBeam.LastConnectedHost.v1"
    private var urlSession: URLSession
    private lazy var backgroundSession: URLSession = {
        let cfg = URLSessionConfiguration.background(withIdentifier: Self.bgSessionIdentifier)
        cfg.isDiscretionary = false
        cfg.sessionSendsLaunchEvents = true
        cfg.waitsForConnectivity = true
        cfg.timeoutIntervalForRequest = 15
        cfg.timeoutIntervalForResource = 300
        cfg.connectionProxyDictionary = [:]
        return URLSession(configuration: cfg, delegate: bgUploadDelegate, delegateQueue: nil)
    }()

    private var webSocketTask: URLSessionWebSocketTask?
    private var heartbeatTimer: Timer?
    private var pathMonitor: NWPathMonitor?
    private var inFlightUploads = 0
    private var feedbackResetTask: Task<Void, Never>?
    private var drainTask: Task<Void, Never>?
    private var bgGraceTaskId: UIBackgroundTaskIdentifier = .invalid
    private var isAttemptingConnect = false
    private var isForeground = false
    private var lifecycleGeneration: UInt64 = 0

    init() {
        signal(SIGPIPE, SIG_IGN)
        self.urlSession = Self.makeSession()

        let existingPending = pendingStore.listAll()
        self.pendingCount = existingPending.count
        if !existingPending.isEmpty {
            self.lastSentThumbnail = pendingStore.latestThumbnail()
        }

        bgUploadDelegate.onUploadSucceeded = { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.sentCountThisSession += 1
                self.refreshPendingState()
                if self.pendingCount == 0 && self.isForeground {
                    self.showTransientFeedback(.sent("暂存照片已全部传完并清除"))
                }
            }
        }

        discovery.onHostDiscovered = { [weak self] host in
            Task { @MainActor [weak self] in
                guard let self, self.isForeground else { return }
                if case .connected = self.state {
                    return
                }
                await self.connect(to: host, alreadyVerified: false)
            }
        }

        // Touch backgroundSession lazily on launch so any background uploads finished while terminated are processed
        _ = backgroundSession
    }

    private static func makeSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 8
        config.timeoutIntervalForResource = 25
        config.waitsForConnectivity = false
        config.httpMaximumConnectionsPerHost = 6
        config.connectionProxyDictionary = [:]
        return URLSession(configuration: config)
    }

    func start() {
        isForeground = true
        endBackgroundGraceTaskIfNeeded()
        lifecycleGeneration &+= 1
        let gen = lifecycleGeneration

        refreshPendingState()
        startNetworkMonitor()

        // 1) Fire single-RTT cached-IP reconnect at t=0ms (also warms HTTP Keep-Alive TCP socket)
        if let cached = loadCachedHost() {
            Task { [weak self] in
                await self?.tryFastReconnect(cached, expectedGen: gen)
            }
        }
        // 2) Simultaneously run dual LAN discovery (mDNS + subnet-directed UDP broadcast)
        discovery.start()
    }

    func handleBecomeActive() {
        if isForeground {
            refreshPendingState()
            if case .connected = state {
                triggerDrainIfNeeded()
            }
            return
        }
        endBackgroundGraceTaskIfNeeded()
        // Recreate a clean foreground URLSession after suspension so no revoked sockets are reused
        urlSession.invalidateAndCancel()
        urlSession = Self.makeSession()
        isAttemptingConnect = false
        state = .searching
        start()
    }

    func handleEnterBackground() {
        isForeground = false
        feedbackResetTask?.cancel()
        feedbackResetTask = nil

        // Always stop LAN discovery & WebSocket heartbeat immediately so no idle BSD sockets survive suspension
        closeSocketOnly()
        discovery.stop()
        stopNetworkMonitor()

        let remainingPending = pendingStore.listAll()
        let hasActiveWork = inFlightUploads > 0 || !remainingPending.isEmpty

        if hasActiveWork {
            // Best-effort background completion:
            // 1) Keep a brief ~25s grace window via beginBackgroundTask to finish in-flight / fast LAN uploads
            // 2) Hand remaining pending files to out-of-process background URLSession if host is known
            // 3) Schedule BGProcessingTask so iOS can also sync later when back on Wi-Fi
            scheduleBackgroundSyncTask()
            if let host = currentOrCachedHost() {
                beginBackgroundGraceWindow(host: host)
            } else {
                completeBackgroundTeardown()
            }
        } else {
            completeBackgroundTeardown()
        }
    }

    private func beginBackgroundGraceWindow(host: DiscoveredHost) {
        endBackgroundGraceTaskIfNeeded()

        bgGraceTaskId = UIApplication.shared.beginBackgroundTask(withName: "SnapBeamBackgroundUpload") { [weak self] in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.handoffRemainingToBackgroundSession(host: host)
                self.completeBackgroundTeardown()
            }
        }

        let expectedGen = lifecycleGeneration
        Task { [weak self] in
            guard let self else { return }
            // Drain any pending queue items right now while we have foreground-grade LAN connectivity
            await self.drainPendingQueueInternal(host: host, expectedGen: expectedGen)

            // Wait briefly for any in-flight RAM uploads (up to 6s)
            var waited = 0
            while self.inFlightUploads > 0 && waited < 60 && !self.isForeground {
                try? await Task.sleep(nanoseconds: 100_000_000)
                waited += 1
            }

            if !self.isForeground {
                if self.pendingStore.count() > 0 {
                    self.handoffRemainingToBackgroundSession(host: host)
                }
                self.completeBackgroundTeardown()
            }
        }
    }

    private func handoffRemainingToBackgroundSession(host: DiscoveredHost) {
        guard let uploadURL = host.httpBaseURL?.appendingPathComponent("upload") else { return }
        let items = pendingStore.listAll()
        guard !items.isEmpty else { return }
        let encodedDev = UIDevice.current.name.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? "iPhone"

        backgroundSession.getAllTasks { [weak self] existingTasks in
            guard let self else { return }
            let activeIds = Set(existingTasks.compactMap { $0.taskDescription })

            for item in items where !activeIds.contains(item.id) {
                var req = URLRequest(url: uploadURL)
                req.httpMethod = "POST"
                req.setValue("image/jpeg", forHTTPHeaderField: "Content-Type")
                req.setValue(encodedDev, forHTTPHeaderField: "X-SnapBeam-Device")

                let task = self.backgroundSession.uploadTask(with: req, fromFile: item.fileURL)
                task.taskDescription = item.id
                task.resume()
            }
        }
    }

    private func completeBackgroundTeardown() {
        guard !isForeground else { return }
        lifecycleGeneration &+= 1
        isAttemptingConnect = false
        drainTask?.cancel()
        drainTask = nil
        isDrainingQueue = false

        closeSocketOnly()
        urlSession.invalidateAndCancel()
        urlSession = Self.makeSession()

        inFlightUploads = 0
        uploadFeedback = .idle
        state = .searching
        if pendingStore.count() == 0 {
            lastSentThumbnail = nil
        }
        endBackgroundGraceTaskIfNeeded()
    }

    private func endBackgroundGraceTaskIfNeeded() {
        if bgGraceTaskId != .invalid {
            UIApplication.shared.endBackgroundTask(bgGraceTaskId)
            bgGraceTaskId = .invalid
        }
    }

    // MARK: - BGProcessingTask (Best-effort background sync when back on LAN)

    func scheduleBackgroundSyncTask() {
        guard pendingStore.count() > 0 else { return }
        let request = BGProcessingTaskRequest(identifier: Self.bgSyncTaskIdentifier)
        request.requiresNetworkConnectivity = true
        request.requiresExternalPower = false
        request.earliestBeginDate = Date(timeIntervalSinceNow: 15)
        try? BGTaskScheduler.shared.submit(request)
    }

    /// Invoked by AppDelegate when iOS grants a BGProcessingTask execution window.
    func performBackgroundSyncTask() async -> Bool {
        let items = pendingStore.listAll()
        guard !items.isEmpty else { return true }

        let tempSession = Self.makeSession()
        defer { tempSession.invalidateAndCancel() }

        var targetHost: DiscoveredHost?
        if let cached = loadCachedHost(),
           let verified = await pingAndFetchHostInfo(cached, timeout: 1.5, using: tempSession) {
            targetHost = verified
        } else if let discovered = await discovery.quickOneShotProbe(timeout: 1.5),
                  let verified = await pingAndFetchHostInfo(discovered, timeout: 1.5, using: tempSession) {
            saveCachedHost(verified)
            targetHost = verified
        }

        guard let host = targetHost,
              let uploadURL = host.httpBaseURL?.appendingPathComponent("upload") else {
            scheduleBackgroundSyncTask()
            return false
        }

        var allOk = true
        for item in items {
            guard let data = try? Data(contentsOf: item.fileURL) else {
                pendingStore.remove(id: item.id)
                continue
            }
            let ok = await uploadJpegBytes(data, to: uploadURL, using: tempSession, timeout: 15)
            if ok {
                pendingStore.remove(id: item.id)
                sentCountThisSession += 1
            } else {
                allOk = false
                break
            }
        }

        refreshPendingState()
        if !allOk {
            scheduleBackgroundSyncTask()
        }
        return allOk
    }

    // MARK: - Network Monitor & Instant Single-RTT Connect

    private func startNetworkMonitor() {
        stopNetworkMonitor()
        let monitor = NWPathMonitor()
        let expectedGen = lifecycleGeneration
        monitor.pathUpdateHandler = { [weak self] path in
            guard path.status == .satisfied else { return }
            Task { @MainActor [weak self] in
                guard let self, self.isForeground, self.lifecycleGeneration == expectedGen else { return }
                if case .connected = self.state {
                    self.triggerDrainIfNeeded()
                } else {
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
        // Single fast /ping (0.65s) verifies PC AND warms Keep-Alive TCP connection in one round-trip!
        if let verified = await pingAndFetchHostInfo(host, timeout: 0.65, using: urlSession) {
            guard isForeground, lifecycleGeneration == expectedGen else { return }
            await connect(to: verified, alreadyVerified: true)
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
        if let verified = await pingAndFetchHostInfo(candidate, timeout: 2.0, using: urlSession) {
            await connect(to: verified, alreadyVerified: true)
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

    func connect(to host: DiscoveredHost, alreadyVerified: Bool = false) async {
        guard isForeground else { return }
        if case .connected(let current) = state, current.ip == host.ip && current.port == host.port {
            triggerDrainIfNeeded()
            return
        }
        guard !isAttemptingConnect else { return }
        isAttemptingConnect = true
        let expectedGen = lifecycleGeneration
        defer { isAttemptingConnect = false }

        closeSocketOnly()
        state = .connecting(host.name)

        let verified: DiscoveredHost
        if alreadyVerified {
            verified = host
        } else {
            guard let fetched = await pingAndFetchHostInfo(host, timeout: 1.2, using: urlSession),
                  isForeground,
                  lifecycleGeneration == expectedGen else {
                if isForeground && lifecycleGeneration == expectedGen {
                    state = .searching
                }
                return
            }
            verified = fetched
        }

        guard isForeground, lifecycleGeneration == expectedGen, let wsURL = verified.wsURL else {
            return
        }

        // Immediately mark connected and start draining queued photos BEFORE waiting on WS hello!
        saveCachedHost(verified)
        state = .connected(verified)
        discovery.setProbingPaused(true)
        triggerDrainIfNeeded()

        let ws = urlSession.webSocketTask(with: wsURL)
        webSocketTask = ws
        ws.resume()
        startHeartbeat(expectedGen: expectedGen)
        listenWebSocket(ws, expectedHost: verified, expectedGen: expectedGen)

        Task {
            let helloPayload: [String: String] = ["type": "hello", "device": UIDevice.current.name]
            if let data = try? JSONSerialization.data(withJSONObject: helloPayload),
               let str = String(data: data, encoding: .utf8) {
                try? await ws.send(.string(str))
            }
        }
    }

    func disconnectAndSearch() {
        closeSocketOnly()
        state = .searching
        guard isForeground else { return }
        discovery.setProbingPaused(false)
        discovery.start()
        discovery.sendUdpProbeBurst()
    }

    // MARK: - Instant Shoot & Send (Direct RAM when online, Auto Temp Queue when offline)

    func sendPhoto(jpegData: Data, previewImage: UIImage?) {
        if let previewImage {
            lastSentThumbnail = previewImage
        }

        // Fast path: already connected -> stream straight from RAM (zero disk write on iPhone!)
        if case .connected(let host) = state, let uploadURL = host.httpBaseURL?.appendingPathComponent("upload") {
            inFlightUploads += 1
            uploadFeedback = .uploading(inFlightUploads + pendingCount)

            let expectedGen = lifecycleGeneration
            let session = urlSession

            Task { [weak self] in
                guard let self else { return }
                let ok = await self.uploadJpegBytes(jpegData, to: uploadURL, using: session, timeout: 12)
                self.inFlightUploads = max(0, self.inFlightUploads - 1)

                if ok {
                    self.sentCountThisSession += 1
                    if self.isForeground && self.lifecycleGeneration == expectedGen {
                        let haptic = UINotificationFeedbackGenerator()
                        haptic.notificationOccurred(.success)
                        if self.inFlightUploads == 0 && self.pendingCount == 0 {
                            self.showTransientFeedback(.sent("已发送到 \(host.name)"))
                        } else if self.inFlightUploads > 0 {
                            self.uploadFeedback = .uploading(self.inFlightUploads + self.pendingCount)
                        }
                    }
                } else {
                    // Never lose a photo if connection dropped mid-upload: auto-buffer to temp queue!
                    _ = self.pendingStore.enqueue(jpegData: jpegData)
                    self.refreshPendingState()
                    if self.isForeground && self.lifecycleGeneration == expectedGen {
                        self.showTransientFeedback(.queued(self.pendingCount))
                        self.disconnectAndSearch()
                    }
                }
            }
            return
        }

        // Offline / Connecting path: immediately buffer into app's private temp queue (NEVER blocks shutter!)
        _ = pendingStore.enqueue(jpegData: jpegData)
        refreshPendingState()

        if case .connecting = state {
            uploadFeedback = .uploading(pendingCount)
        } else {
            showTransientFeedback(.queued(pendingCount))
            // Actively try reconnecting right away in case PC just woke up
            if isForeground {
                discovery.setProbingPaused(false)
                discovery.sendUdpProbeBurst()
                if let cached = loadCachedHost() {
                    let gen = lifecycleGeneration
                    Task { [weak self] in
                        await self?.tryFastReconnect(cached, expectedGen: gen)
                    }
                }
            }
        }
    }

    func retryPendingUploadsNow() {
        refreshPendingState()
        if case .connected = state {
            triggerDrainIfNeeded()
        } else {
            discovery.setProbingPaused(false)
            discovery.sendUdpProbeBurst()
            if let cached = loadCachedHost() {
                let gen = lifecycleGeneration
                Task { [weak self] in
                    await self?.tryFastReconnect(cached, expectedGen: gen)
                }
            }
        }
    }

    func clearPendingUploads() {
        drainTask?.cancel()
        drainTask = nil
        isDrainingQueue = false
        pendingStore.clearAll()
        refreshPendingState()
        if pendingCount == 0 {
            showTransientFeedback(.sent("已清空待传暂存"))
        }
    }

    private func triggerDrainIfNeeded() {
        guard case .connected(let host) = state else { return }
        guard pendingStore.count() > 0 else {
            refreshPendingState()
            return
        }
        guard drainTask == nil else { return }

        let expectedGen = lifecycleGeneration
        drainTask = Task { [weak self] in
            guard let self else { return }
            await self.drainPendingQueueInternal(host: host, expectedGen: expectedGen)
            self.drainTask = nil
        }
    }

    private func drainPendingQueueInternal(host: DiscoveredHost, expectedGen: UInt64) async {
        guard let uploadURL = host.httpBaseURL?.appendingPathComponent("upload") else { return }
        let items = pendingStore.listAll()
        guard !items.isEmpty else {
            refreshPendingState()
            return
        }

        isDrainingQueue = true
        defer { isDrainingQueue = false }

        var uploadedAny = false
        let session = urlSession

        for item in items {
            if Task.isCancelled || lifecycleGeneration != expectedGen { break }
            guard let data = try? Data(contentsOf: item.fileURL) else {
                pendingStore.remove(id: item.id)
                refreshPendingState()
                continue
            }

            if isForeground {
                uploadFeedback = .uploading(max(1, pendingStore.count()))
            }

            let ok = await uploadJpegBytes(data, to: uploadURL, using: session, timeout: 15)
            if ok {
                // Immediately delete temp file upon Windows HTTP 200 receipt!
                pendingStore.remove(id: item.id)
                sentCountThisSession += 1
                uploadedAny = true
                refreshPendingState()
            } else {
                // Connection dropped while draining -> stop and reconnect, keeping remaining files safe
                if isForeground && lifecycleGeneration == expectedGen {
                    showTransientFeedback(.queued(pendingCount))
                    disconnectAndSearch()
                }
                return
            }
        }

        refreshPendingState()
        if uploadedAny && pendingCount == 0 && isForeground && lifecycleGeneration == expectedGen {
            let haptic = UINotificationFeedbackGenerator()
            haptic.notificationOccurred(.success)
            showTransientFeedback(.sent("暂存照片已全部上传并清除"))
        }
    }

    private func refreshPendingState() {
        pendingCount = pendingStore.count()
        if pendingCount > 0 && lastSentThumbnail == nil {
            lastSentThumbnail = pendingStore.latestThumbnail()
        }
    }

    private func uploadJpegBytes(_ jpegData: Data, to uploadURL: URL, using session: URLSession, timeout: TimeInterval) async -> Bool {
        var req = URLRequest(url: uploadURL)
        req.httpMethod = "POST"
        req.timeoutInterval = timeout
        req.setValue("image/jpeg", forHTTPHeaderField: "Content-Type")
        let encodedDev = UIDevice.current.name.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? "iPhone"
        req.setValue(encodedDev, forHTTPHeaderField: "X-SnapBeam-Device")
        req.httpBody = jpegData

        do {
            let (_, response) = try await session.data(for: req)
            if let http = response as? HTTPURLResponse, (200...299).contains(http.statusCode) {
                return true
            }
            return false
        } catch {
            return false
        }
    }

    private func showTransientFeedback(_ fb: UploadFeedback) {
        uploadFeedback = fb
        feedbackResetTask?.cancel()
        feedbackResetTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 2_300_000_000)
            guard !Task.isCancelled else { return }
            if self?.inFlightUploads == 0 && self?.isDrainingQueue == false {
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

    private func pingAndFetchHostInfo(_ host: DiscoveredHost, timeout: TimeInterval, using session: URLSession) async -> DiscoveredHost? {
        guard let url = host.httpBaseURL?.appendingPathComponent("ping") else { return nil }
        var req = URLRequest(url: url)
        req.timeoutInterval = timeout
        req.cachePolicy = .reloadIgnoringLocalAndRemoteCacheData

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
        heartbeatTimer = Timer.scheduledTimer(withTimeInterval: 5.0, repeats: true) { [weak self] _ in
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

    private func currentOrCachedHost() -> DiscoveredHost? {
        if case .connected(let host) = state { return host }
        return loadCachedHost()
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
