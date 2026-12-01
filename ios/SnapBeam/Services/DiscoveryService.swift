import Foundation
import Darwin

/// Dual LAN discovery on iOS:
/// 1) Native Bonjour / mDNS (_snapbeam._tcp) via NetServiceBrowser
/// 2) UDP Broadcast Probe & Beacon Listener on port 45820
final class DiscoveryService: NSObject, ObservableObject {
    @Published private(set) var hosts: [DiscoveredHost] = []

    var onHostDiscovered: ((DiscoveredHost) -> Void)?

    private let discoveryPort: UInt16 = 27450
    private var serviceBrowser: NetServiceBrowser?
    private var resolvingServices: [NetService] = []

    private var udpSocket: Int32 = -1
    private var udpListenQueue = DispatchQueue(label: "com.nauuuu.snapbeam.udp.listen", qos: .userInitiated)
    private var probeTimer: DispatchSourceTimer?
    private var isRunning = false

    func start() {
        guard !isRunning else {
            sendUdpProbeBurst()
            return
        }
        isRunning = true
        startBonjour()
        startUdpDiscovery()
    }

    func stop() {
        isRunning = false
        serviceBrowser?.stop()
        serviceBrowser = nil
        resolvingServices.removeAll()

        probeTimer?.cancel()
        probeTimer = nil

        if udpSocket >= 0 {
            close(udpSocket)
            udpSocket = -1
        }
    }

    deinit {
        stop()
    }

    // MARK: - Bonjour (mDNS)

    private func startBonjour() {
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            let browser = NetServiceBrowser()
            browser.delegate = self
            browser.searchForServices(ofType: "_snapbeam._tcp.", inDomain: "local.")
            self.serviceBrowser = browser
        }
    }

    // MARK: - UDP Broadcast Discovery

    private func startUdpDiscovery() {
        udpListenQueue.async { [weak self] in
            guard let self else { return }
            let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
            guard fd >= 0 else { return }

            var yes: Int32 = 1
            setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
            setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &yes, socklen_t(MemoryLayout<Int32>.size))
            setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &yes, socklen_t(MemoryLayout<Int32>.size))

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
                // Fallback: bind to ephemeral port so we can still send probes & receive unicast replies
                addr.sin_port = 0
                _ = withUnsafePointer(to: &addr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                }
            }

            self.udpSocket = fd
            self.startProbeTimer()
            self.sendUdpProbeBurst()

            var buffer = [UInt8](repeating: 0, count: 2048)
            while self.isRunning && self.udpSocket >= 0 {
                var senderAddr = sockaddr_in()
                var senderLen = socklen_t(MemoryLayout<sockaddr_in>.size)
                let count = withUnsafeMutablePointer(to: &senderAddr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        recvfrom(fd, &buffer, buffer.count, 0, $0, &senderLen)
                    }
                }
                if count <= 0 {
                    if !self.isRunning { break }
                    usleep(100_000)
                    continue
                }
                let data = Data(buffer[0..<count])
                self.handleUdpPayload(data)
            }
        }
    }

    private func startProbeTimer() {
        let timer = DispatchSource.makeTimerSource(queue: DispatchQueue.global(qos: .utility))
        timer.schedule(deadline: .now() + 2.0, repeating: 2.5)
        timer.setEventHandler { [weak self] in
            self?.sendUdpProbe()
        }
        timer.resume()
        probeTimer = timer
    }

    func sendUdpProbeBurst() {
        sendUdpProbe()
        DispatchQueue.global(qos: .userInitiated).asyncAfter(deadline: .now() + 0.25) { [weak self] in
            self?.sendUdpProbe()
        }
        DispatchQueue.global(qos: .userInitiated).asyncAfter(deadline: .now() + 0.7) { [weak self] in
            self?.sendUdpProbe()
        }
    }

    private func sendUdpProbe() {
        let fd = udpSocket
        guard fd >= 0 else { return }

        let message = Array("SNAPBEAM_DISCOVER_V1".utf8)
        var target = sockaddr_in()
        target.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        target.sin_family = sa_family_t(AF_INET)
        target.sin_port = discoveryPort.bigEndian
        target.sin_addr = in_addr(s_addr: INADDR_BROADCAST)

        _ = withUnsafePointer(to: &target) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                sendto(fd, message, message.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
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
        service.resolve(withTimeout: 4.0)
    }

    func netServiceDidResolveAddress(_ sender: NetService) {
        defer { resolvingServices.removeAll { $0 == sender } }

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
        resolvingServices.removeAll { $0 == sender }
    }
}
