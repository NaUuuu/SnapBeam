import Foundation
import Darwin

/// Dual LAN discovery on iOS:
/// 1) Native Bonjour / mDNS (_snapbeam._tcp) via NetServiceBrowser
/// 2) Subnet-directed + global UDP Broadcast Probe & Beacon Listener on port 27450
/// Safely tears down all sockets on background and recreates fresh sockets on foreground.
final class DiscoveryService: NSObject, ObservableObject {
    @Published private(set) var hosts: [DiscoveredHost] = []

    var onHostDiscovered: ((DiscoveredHost) -> Void)?

    private let discoveryPort: UInt16 = 27450
    private var serviceBrowser: NetServiceBrowser?
    private var resolvingServices: [NetService] = []

    private let stateLock = NSLock()
    private var udpSocket: Int32 = -1
    private var isRunning = false
    private var isProbePaused = false
    private var generation: UInt64 = 0

    private let udpListenQueue = DispatchQueue(label: "com.nauuuu.snapbeam.udp.listen", qos: .userInitiated)
    private let udpSendQueue = DispatchQueue(label: "com.nauuuu.snapbeam.udp.send", qos: .userInitiated)
    private var probeTimer: DispatchSourceTimer?

    override init() {
        super.init()
        signal(SIGPIPE, SIG_IGN)
    }

    func start() {
        stateLock.lock()
        isProbePaused = false
        if isRunning {
            stateLock.unlock()
            sendUdpProbeBurst()
            return
        }
        isRunning = true
        generation &+= 1
        let activeGen = generation
        stateLock.unlock()

        startBonjour()
        startUdpDiscovery(expectedGen: activeGen)
    }

    func setProbingPaused(_ paused: Bool) {
        stateLock.lock()
        isProbePaused = paused
        stateLock.unlock()
    }

    func stop() {
        stateLock.lock()
        isRunning = false
        isProbePaused = true
        generation &+= 1
        let fdToShutdown = udpSocket
        stateLock.unlock()

        if fdToShutdown >= 0 {
            Darwin.shutdown(fdToShutdown, SHUT_RDWR)
        }

        probeTimer?.cancel()
        probeTimer = nil

        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            self.serviceBrowser?.delegate = nil
            self.serviceBrowser?.stop()
            self.serviceBrowser = nil
            for svc in self.resolvingServices {
                svc.delegate = nil
                svc.stop()
            }
            self.resolvingServices.removeAll()
        }
    }

    deinit {
        stop()
    }

    /// Lightweight one-shot UDP discovery used by background sync tasks when cached IP is unreachable.
    func quickOneShotProbe(timeout: TimeInterval = 1.4) async -> DiscoveredHost? {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .utility).async { [discoveryPort] in
                let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
                guard fd >= 0 else {
                    continuation.resume(returning: nil)
                    return
                }
                defer { Darwin.close(fd) }

                var yes: Int32 = 1
                setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &yes, socklen_t(MemoryLayout<Int32>.size))
                setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))
                let secs = Int(timeout)
                let usecs = Int32((timeout - Double(secs)) * 1_000_000)
                var tv = timeval(tv_sec: secs, tv_usec: max(100_000, usecs))
                setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

                Self.sendProbePackets(on: fd, port: discoveryPort)

                var buffer = [UInt8](repeating: 0, count: 2048)
                var senderAddr = sockaddr_in()
                var senderLen = socklen_t(MemoryLayout<sockaddr_in>.size)
                let count = withUnsafeMutablePointer(to: &senderAddr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        recvfrom(fd, &buffer, buffer.count, 0, $0, &senderLen)
                    }
                }
                if count > 0 {
                    let data = Data(buffer[0..<count])
                    if let pkt = try? JSONDecoder().decode(UdpDiscoveryPacket.self, from: data),
                       pkt.app == "SnapBeam",
                       let ip = pkt.ip, !ip.isEmpty,
                       let port = pkt.port {
                        let host = DiscoveredHost(
                            id: pkt.id ?? "\(ip):\(port)",
                            name: pkt.name ?? ip,
                            ip: ip,
                            port: port,
                            lastSeen: Date()
                        )
                        continuation.resume(returning: host)
                        return
                    }
                }
                continuation.resume(returning: nil)
            }
        }
    }

    private func isCurrentGeneration(_ gen: UInt64) -> Bool {
        stateLock.lock()
        let ok = isRunning && generation == gen
        stateLock.unlock()
        return ok
    }

    // MARK: - Bonjour (mDNS)

    private func startBonjour() {
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            self.serviceBrowser?.delegate = nil
            self.serviceBrowser?.stop()
            let browser = NetServiceBrowser()
            browser.delegate = self
            browser.searchForServices(ofType: "_snapbeam._tcp.", inDomain: "local.")
            self.serviceBrowser = browser
        }
    }

    // MARK: - UDP Broadcast Discovery

    private func startUdpDiscovery(expectedGen: UInt64) {
        udpListenQueue.async { [weak self] in
            guard let self, self.isCurrentGeneration(expectedGen) else { return }

            let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
            guard fd >= 0 else { return }

            var yes: Int32 = 1
            setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
            setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &yes, socklen_t(MemoryLayout<Int32>.size))
            setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &yes, socklen_t(MemoryLayout<Int32>.size))
            setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))

            var tv = timeval(tv_sec: 0, tv_usec: 400_000)
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

            var addr = sockaddr_in()
            addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            addr.sin_family = sa_family_t(AF_INET)
            addr.sin_port = self.discoveryPort.bigEndian
            addr.sin_addr = in_addr(s_addr: INADDR_ANY)

            let bindRes = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }

            if bindRes != 0 {
                addr.sin_port = 0
                _ = withUnsafePointer(to: &addr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                }
            }

            self.stateLock.lock()
            if !self.isRunning || self.generation != expectedGen {
                self.stateLock.unlock()
                Darwin.close(fd)
                return
            }
            self.udpSocket = fd
            self.stateLock.unlock()

            self.startProbeTimer(expectedGen: expectedGen)
            self.sendUdpProbeBurst()

            var buffer = [UInt8](repeating: 0, count: 2048)
            while self.isCurrentGeneration(expectedGen) {
                var senderAddr = sockaddr_in()
                var senderLen = socklen_t(MemoryLayout<sockaddr_in>.size)
                let count = withUnsafeMutablePointer(to: &senderAddr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        recvfrom(fd, &buffer, buffer.count, 0, $0, &senderLen)
                    }
                }
                if count > 0 {
                    let data = Data(buffer[0..<count])
                    self.handleUdpPayload(data)
                } else {
                    let err = errno
                    if err == EAGAIN || err == EWOULDBLOCK || err == EINTR {
                        continue
                    }
                    break
                }
            }

            self.stateLock.lock()
            if self.udpSocket == fd {
                self.udpSocket = -1
            }
            self.stateLock.unlock()
            Darwin.close(fd)
        }
    }

    private func startProbeTimer(expectedGen: UInt64) {
        probeTimer?.cancel()
        let timer = DispatchSource.makeTimerSource(queue: udpSendQueue)
        timer.schedule(deadline: .now() + 1.5, repeating: 1.8)
        timer.setEventHandler { [weak self] in
            guard let self, self.isCurrentGeneration(expectedGen) else { return }
            self.stateLock.lock()
            let paused = self.isProbePaused
            self.stateLock.unlock()
            if !paused {
                self.sendUdpProbeInternal()
            }
        }
        timer.resume()
        probeTimer = timer
    }

    func sendUdpProbeBurst() {
        udpSendQueue.async { [weak self] in
            self?.sendUdpProbeInternal()
        }
        udpSendQueue.asyncAfter(deadline: .now() + 0.12) { [weak self] in
            self?.sendUdpProbeInternal()
        }
        udpSendQueue.asyncAfter(deadline: .now() + 0.35) { [weak self] in
            self?.sendUdpProbeInternal()
        }
    }

    private func sendUdpProbeInternal() {
        stateLock.lock()
        let fd = isRunning ? udpSocket : -1
        stateLock.unlock()
        guard fd >= 0 else { return }
        Self.sendProbePackets(on: fd, port: discoveryPort)
    }

    /// Sends discovery probe to both every active IPv4 subnet directed broadcast (e.g. 192.168.0.255)
    /// and global 255.255.255.255 for fast, reliable LAN response across all routers.
    private static func sendProbePackets(on fd: Int32, port: UInt16) {
        let message = Array("SNAPBEAM_DISCOVER_V1".utf8)
        var targets = getSubnetBroadcastAddresses()
        targets.insert(INADDR_BROADCAST)

        for addrRaw in targets {
            var target = sockaddr_in()
            target.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            target.sin_family = sa_family_t(AF_INET)
            target.sin_port = port.bigEndian
            target.sin_addr = in_addr(s_addr: addrRaw)

            _ = withUnsafePointer(to: &target) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    sendto(fd, message, message.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }
    }

    private static func getSubnetBroadcastAddresses() -> Set<in_addr_t> {
        var result = Set<in_addr_t>()
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return result }
        defer { freeifaddrs(ifaddr) }

        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let current = ptr {
            defer { ptr = current.pointee.ifa_next }
            let flags = Int32(current.pointee.ifa_flags)
            guard (flags & IFF_UP) != 0,
                  (flags & IFF_RUNNING) != 0,
                  (flags & IFF_LOOPBACK) == 0,
                  (flags & IFF_BROADCAST) != 0,
                  let sa = current.pointee.ifa_addr,
                  sa.pointee.sa_family == sa_family_t(AF_INET) else {
                continue
            }

            if let dst = current.pointee.ifa_dstaddr, dst.pointee.sa_family == sa_family_t(AF_INET) {
                let sin = dst.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
                if sin.sin_addr.s_addr != 0 {
                    result.insert(sin.sin_addr.s_addr)
                    continue
                }
            }

            if let mask = current.pointee.ifa_netmask, mask.pointee.sa_family == sa_family_t(AF_INET) {
                let ipSin = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
                let maskSin = mask.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
                let bcast = ipSin.sin_addr.s_addr | ~maskSin.sin_addr.s_addr
                if bcast != 0 {
                    result.insert(bcast)
                }
            }
        }
        return result
    }

    private struct UdpDiscoveryPacket: Decodable {
        let app: String?
        let id: String?
        let name: String?
        let ip: String?
        let port: Int?
    }

    private func handleUdpPayload(_ data: Data) {
        guard let pkt = try? JSONDecoder().decode(UdpDiscoveryPacket.self, from: data),
              pkt.app == "SnapBeam",
              let ip = pkt.ip, !ip.isEmpty,
              let port = pkt.port else { return }

        let host = DiscoveredHost(
            id: pkt.id ?? "\(ip):\(port)",
            name: pkt.name ?? ip,
            ip: ip,
            port: port,
            lastSeen: Date()
        )
        registerHost(host)
    }

    private func registerHost(_ host: DiscoveredHost) {
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            if let idx = self.hosts.firstIndex(where: { $0.id == host.id || ($0.ip == host.ip && $0.port == host.port) }) {
                self.hosts[idx] = host
            } else {
                self.hosts.append(host)
            }
            self.onHostDiscovered?(host)
        }
    }
}

// MARK: - NetServiceBrowserDelegate & NetServiceDelegate

extension DiscoveryService: NetServiceBrowserDelegate, NetServiceDelegate {
    func netServiceBrowser(_ browser: NetServiceBrowser, didFind service: NetService, moreComing: Bool) {
        resolvingServices.append(service)
        service.delegate = self
        service.resolve(withTimeout: 3.0)
    }

    func netServiceDidResolveAddress(_ sender: NetService) {
        defer {
            sender.delegate = nil
            resolvingServices.removeAll { $0 === sender }
        }

        guard let addresses = sender.addresses else { return }
        var ipv4String: String?

        for addrData in addresses {
            addrData.withUnsafeBytes { ptr in
                guard let base = ptr.baseAddress?.assumingMemoryBound(to: sockaddr.self) else { return }
                if base.pointee.sa_family == sa_family_t(AF_INET) {
                    var sin = ptr.baseAddress!.assumingMemoryBound(to: sockaddr_in.self).pointee
                    var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                    inet_ntop(AF_INET, &sin.sin_addr, &buf, socklen_t(INET_ADDRSTRLEN))
                    ipv4String = String(cString: buf)
                }
            }
            if ipv4String != nil { break }
        }

        guard let ip = ipv4String, sender.port > 0 else { return }

        var hostId = "\(ip):\(sender.port)"
        var hostName = sender.name

        if let txtData = sender.txtRecordData() {
            let dict = NetService.dictionary(fromTXTRecord: txtData)
            if let idData = dict["id"], let idStr = String(data: idData, encoding: .utf8), !idStr.isEmpty {
                hostId = idStr
            }
            if let nameData = dict["name"], let nameStr = String(data: nameData, encoding: .utf8), !nameStr.isEmpty {
                hostName = nameStr
            }
        }

        let host = DiscoveredHost(
            id: hostId,
            name: hostName,
            ip: ip,
            port: sender.port,
            lastSeen: Date()
        )
        registerHost(host)
    }

    func netService(_ sender: NetService, didNotResolve errorDict: [String: NSNumber]) {
        sender.delegate = nil
        resolvingServices.removeAll { $0 === sender }
    }
}
