import Foundation

struct DiscoveredHost: Identifiable, Codable, Equatable {
    let id: String
    var name: String
    var ip: String
    var port: Int
    var lastSeen: Date

    var httpBaseURL: URL? {
        URL(string: "http://\(ip):\(port)")
    }

    var wsURL: URL? {
        let device = UIDeviceNameHelper.encodedDeviceName
        return URL(string: "ws://\(ip):\(port)/ws?device=\(device)")
    }
}

enum UIDeviceNameHelper {
    static var deviceName: String {
        #if os(iOS)
        return "iPhone"
        #else
        return "SnapBeam-iOS"
        #endif
    }

    static var encodedDeviceName: String {
        deviceName.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? "iPhone"
    }
}
