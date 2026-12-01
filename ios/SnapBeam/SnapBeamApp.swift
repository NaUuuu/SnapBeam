import SwiftUI
import Darwin

@main
struct SnapBeamApp: App {
    @StateObject private var camera = CameraService()
    @StateObject private var client = BeamClient()
    @Environment(\.scenePhase) private var scenePhase
    @State private var didBootstrap = false

    init() {
        signal(SIGPIPE, SIG_IGN)
    }

    var body: some Scene {
        WindowGroup {
            CameraView(camera: camera, client: client)
                .onAppear {
                    guard !didBootstrap else { return }
                    didBootstrap = true
                    camera.onPhotoCaptured = { jpegData, thumb in
                        client.sendPhoto(jpegData: jpegData, previewImage: thumb)
                    }
                    client.start()
                    camera.checkPermissionsAndStart()
                }
                .onChange(of: scenePhase) { phase in
                    switch phase {
                    case .active:
                        guard didBootstrap else { return }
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
