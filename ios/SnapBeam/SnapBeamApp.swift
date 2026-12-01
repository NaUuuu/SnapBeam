import SwiftUI

@main
struct SnapBeamApp: App {
    @StateObject private var camera = CameraService()
    @StateObject private var client = BeamClient()
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            CameraView(camera: camera, client: client)
                .onAppear {
                    camera.onPhotoCaptured = { jpegData, thumb in
                        client.sendPhoto(jpegData: jpegData, previewImage: thumb)
                    }
                    // Start LAN connection & discovery immediately in parallel with camera startup
                    client.start()
                    camera.checkPermissionsAndStart()
                }
                .onChange(of: scenePhase) { phase in
                    switch phase {
                    case .active:
                        client.handleBecomeActive()
                        camera.startSession()
                    case .background:
                        client.handleEnterBackground()
                        camera.stopSession()
                    default:
                        break
                    }
                }
        }
    }
}
