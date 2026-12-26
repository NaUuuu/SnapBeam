import SwiftUI
import UIKit
import BackgroundTasks
import Darwin

final class SnapBeamAppDelegate: NSObject, UIApplicationDelegate {
    func application(
        _ application: UIApplication,
        didFinishLaunchingWithOptions launchOptions: [UIApplication.LaunchOptionsKey: Any]? = nil
    ) -> Bool {
        signal(SIGPIPE, SIG_IGN)

        // Register best-effort background upload sync task for queued offline photos
        BGTaskScheduler.shared.register(
            forTaskWithIdentifier: BeamClient.bgSyncTaskIdentifier,
            using: nil
        ) { task in
            guard let processingTask = task as? BGProcessingTask else {
                task.setTaskCompleted(success: false)
                return
            }
            let work = Task { @MainActor in
                let ok = await BeamClient.shared.performBackgroundSyncTask()
                processingTask.setTaskCompleted(success: ok)
            }
            processingTask.expirationHandler = {
                work.cancel()
            }
        }

        // Start LAN cached-IP reconnect + discovery at t=0ms before SwiftUI lays out the first frame
        Task { @MainActor in
            BeamClient.shared.start()
        }

        return true
    }

    func application(
        _ application: UIApplication,
        handleEventsForBackgroundURLSession identifier: String,
        completionHandler: @escaping () -> Void
    ) {
        if identifier == BeamClient.bgSessionIdentifier {
            Task { @MainActor in
                BeamClient.shared.bgUploadDelegate.backgroundSessionCompletionHandler = completionHandler
            }
        } else {
            completionHandler()
        }
    }
}

@main
struct SnapBeamApp: App {
    @UIApplicationDelegateAdaptor(SnapBeamAppDelegate.self) private var appDelegate
    @StateObject private var camera = CameraService()
    @ObservedObject private var client = BeamClient.shared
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
