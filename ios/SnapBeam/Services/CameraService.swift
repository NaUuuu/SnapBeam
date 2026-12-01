import AVFoundation
import UIKit

enum CaptureQuality: String, CaseIterable {
    case high = "高清"
    case fast = "极速"

    var jpegCompression: CGFloat {
        switch self {
        case .high: return 0.90
        case .fast: return 0.78
        }
    }
}

struct ZoomPreset: Identifiable, Equatable {
    let id: String
    let label: String
    let displayFactor: CGFloat
    let deviceZoomFactor: CGFloat
}

/// Native AVFoundation camera engine modeled after Apple's iPhone Camera.
/// Photos stay strictly in volatile memory — NEVER written to Photos Library or disk.
/// Handles background suspension and media-server reset recovery cleanly.
final class CameraService: NSObject, ObservableObject {
    let session = AVCaptureSession()

    @Published var authorizationGranted = false
    @Published var authorizationDenied = false
    @Published var flashMode: AVCaptureDevice.FlashMode = .auto
    @Published var isUsingFrontCamera = false
    @Published var currentDisplayZoom: CGFloat = 1.0
    @Published var zoomPresets: [ZoomPreset] = []
    @Published var quality: CaptureQuality = .high
    @Published var showGrid: Bool = false
    @Published var shutterFlashTrigger = false

    var onPhotoCaptured: ((Data, UIImage?) -> Void)?

    private let sessionQueue = DispatchQueue(label: "com.nauuuu.snapbeam.camera.session", qos: .userInitiated)
    private let photoOutput = AVCapturePhotoOutput()
    private var currentInput: AVCaptureDeviceInput?
    private var currentDevice: AVCaptureDevice?
    private var baseWideZoomFactor: CGFloat = 1.0
    private var isConfigured = false
    private var observersInstalled = false

    override init() {
        super.init()
        installSessionObservers()
    }

    deinit {
        NotificationCenter.default.removeObserver(self)
    }

    private func installSessionObservers() {
        guard !observersInstalled else { return }
        observersInstalled = true

        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleRuntimeError(_:)),
            name: .AVCaptureSessionRuntimeError,
            object: session
        )
        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleInterruptionEnded(_:)),
            name: .AVCaptureSessionInterruptionEnded,
            object: session
        )
    }

    @objc private func handleRuntimeError(_ notification: Notification) {
        sessionQueue.async { [weak self] in
            guard let self else { return }
            if let err = notification.userInfo?[AVCaptureSessionErrorKey] as? AVError,
               err.code == .mediaServicesWereReset {
                self.isConfigured = false
                self.setupSession(front: self.isUsingFrontCamera)
                self.isConfigured = true
            }
            if !self.session.isRunning {
                self.session.startRunning()
            }
        }
    }

    @objc private func handleInterruptionEnded(_ notification: Notification) {
        startSession()
    }

    func checkPermissionsAndStart() {
        switch AVCaptureDevice.authorizationStatus(for: .video) {
        case .authorized:
            DispatchQueue.main.async { self.authorizationGranted = true }
            configureAndStart()
        case .notDetermined:
            AVCaptureDevice.requestAccess(for: .video) { [weak self] granted in
                DispatchQueue.main.async {
                    self?.authorizationGranted = granted
                    self?.authorizationDenied = !granted
                }
                if granted {
                    self?.configureAndStart()
                }
            }
        default:
            DispatchQueue.main.async { self.authorizationDenied = true }
        }
    }

    func startSession() {
        guard AVCaptureDevice.authorizationStatus(for: .video) == .authorized else { return }
        sessionQueue.async { [weak self] in
            guard let self else { return }
            if !self.isConfigured {
                self.setupSession(front: self.isUsingFrontCamera)
                self.isConfigured = true
            }
            if !self.session.isRunning {
                self.session.startRunning()
            }
        }
    }

    func stopSession() {
        // Request brief background execution time so stopRunning() completes cleanly before iOS suspends
        var bgTask: UIBackgroundTaskIdentifier = .invalid
        bgTask = UIApplication.shared.beginBackgroundTask(withName: "SnapBeamStopCamera") {
            if bgTask != .invalid {
                UIApplication.shared.endBackgroundTask(bgTask)
                bgTask = .invalid
            }
        }

        sessionQueue.async { [weak self] in
            if let self, self.session.isRunning {
                self.session.stopRunning()
            }
            DispatchQueue.main.async {
                if bgTask != .invalid {
                    UIApplication.shared.endBackgroundTask(bgTask)
                    bgTask = .invalid
                }
            }
        }
    }

    private func configureAndStart() {
        sessionQueue.async { [weak self] in
            guard let self else { return }
            if !self.isConfigured {
                self.setupSession(front: false)
                self.isConfigured = true
            }
            if !self.session.isRunning {
                self.session.startRunning()
            }
        }
    }

    private func discoverBestDevice(front: Bool) -> AVCaptureDevice? {
        if front {
            return AVCaptureDevice.default(.builtInWideAngleCamera, for: .video, position: .front)
        }
        let types: [AVCaptureDevice.DeviceType] = [
            .builtInTripleCamera,
            .builtInDualWideCamera,
            .builtInDualCamera,
            .builtInWideAngleCamera
        ]
        let discovery = AVCaptureDevice.DiscoverySession(deviceTypes: types, mediaType: .video, position: .back)
        return discovery.devices.first
    }

    private func setupSession(front: Bool) {
        session.beginConfiguration()
        session.sessionPreset = .photo

        if let existing = currentInput {
            session.removeInput(existing)
            currentInput = nil
        }

        guard let device = discoverBestDevice(front: front),
              let input = try? AVCaptureDeviceInput(device: device),
              session.canAddInput(input) else {
            session.commitConfiguration()
            return
        }

        session.addInput(input)
        currentInput = input
        currentDevice = device

        if !session.outputs.contains(photoOutput) && session.canAddOutput(photoOutput) {
            session.addOutput(photoOutput)
            photoOutput.isHighResolutionCaptureEnabled = true
        }

        var wideFactor: CGFloat = 1.0
        var presets: [ZoomPreset] = []

        if !front {
            let switchFactors = device.virtualDeviceSwitchOverVideoZoomFactors.map { CGFloat(truncating: $0) }
            if device.deviceType == .builtInTripleCamera || device.deviceType == .builtInDualWideCamera {
                wideFactor = switchFactors.first ?? 2.0
                presets.append(ZoomPreset(id: "0.5", label: ".5", displayFactor: 0.5, deviceZoomFactor: 1.0))
                presets.append(ZoomPreset(id: "1", label: "1", displayFactor: 1.0, deviceZoomFactor: wideFactor))
                presets.append(ZoomPreset(id: "2", label: "2", displayFactor: 2.0, deviceZoomFactor: min(wideFactor * 2.0, device.maxAvailableVideoZoomFactor)))
                if switchFactors.count >= 2 {
                    let teleDisplay = round((switchFactors[1] / wideFactor) * 10) / 10
                    if teleDisplay >= 2.5 {
                        let lbl = teleDisplay.truncatingRemainder(dividingBy: 1) == 0 ? "\(Int(teleDisplay))" : String(format: "%.1f", teleDisplay)
                        presets.append(ZoomPreset(id: lbl, label: lbl, displayFactor: teleDisplay, deviceZoomFactor: switchFactors[1]))
                    }
                } else {
                    presets.append(ZoomPreset(id: "3", label: "3", displayFactor: 3.0, deviceZoomFactor: min(wideFactor * 3.0, device.maxAvailableVideoZoomFactor)))
                }
            } else {
                wideFactor = 1.0
                presets.append(ZoomPreset(id: "1", label: "1", displayFactor: 1.0, deviceZoomFactor: 1.0))
                presets.append(ZoomPreset(id: "2", label: "2", displayFactor: 2.0, deviceZoomFactor: min(2.0, device.maxAvailableVideoZoomFactor)))
            }

            try? device.lockForConfiguration()
            device.videoZoomFactor = min(wideFactor, device.maxAvailableVideoZoomFactor)
            if device.isFocusModeSupported(.continuousAutoFocus) {
                device.focusMode = .continuousAutoFocus
            }
            if device.isExposureModeSupported(.continuousAutoExposure) {
                device.exposureMode = .continuousAutoExposure
            }
            device.unlockForConfiguration()
        } else {
            wideFactor = 1.0
            presets = []
        }

        baseWideZoomFactor = wideFactor
        session.commitConfiguration()

        DispatchQueue.main.async {
            self.isUsingFrontCamera = front
            self.zoomPresets = presets
            self.currentDisplayZoom = 1.0
        }
    }

    func switchCamera() {
        let nextFront = !isUsingFrontCamera
        sessionQueue.async { [weak self] in
            self?.setupSession(front: nextFront)
        }
    }

    func cycleFlashMode() {
        switch flashMode {
        case .auto: flashMode = .on
        case .on: flashMode = .off
        case .off: flashMode = .auto
        @unknown default: flashMode = .auto
        }
    }

    func selectZoomPreset(_ preset: ZoomPreset) {
        sessionQueue.async { [weak self] in
            guard let self, let device = self.currentDevice else { return }
            let target = max(device.minAvailableVideoZoomFactor, min(preset.deviceZoomFactor, device.maxAvailableVideoZoomFactor))
            try? device.lockForConfiguration()
            device.ramp(toVideoZoomFactor: target, withRate: 16.0)
            device.unlockForConfiguration()

            DispatchQueue.main.async {
                self.currentDisplayZoom = preset.displayFactor
            }
        }
    }

    func applyPinchZoom(scale: CGFloat, startDisplayZoom: CGFloat) {
        sessionQueue.async { [weak self] in
            guard let self, let device = self.currentDevice else { return }
            let minDisplay = device.minAvailableVideoZoomFactor / self.baseWideZoomFactor
            let maxDisplay = min(10.0, device.maxAvailableVideoZoomFactor / self.baseWideZoomFactor)
            let targetDisplay = max(minDisplay, min(startDisplayZoom * scale, maxDisplay))
            let targetDeviceZoom = max(device.minAvailableVideoZoomFactor, min(targetDisplay * self.baseWideZoomFactor, device.maxAvailableVideoZoomFactor))

            try? device.lockForConfiguration()
            device.videoZoomFactor = targetDeviceZoom
            device.unlockForConfiguration()

            DispatchQueue.main.async {
                self.currentDisplayZoom = targetDisplay
            }
        }
    }

    func focusAndExpose(at devicePoint: CGPoint) {
        sessionQueue.async { [weak self] in
            guard let self, let device = self.currentDevice else { return }
            do {
                try device.lockForConfiguration()
                if device.isFocusPointOfInterestSupported && device.isFocusModeSupported(.autoFocus) {
                    device.focusPointOfInterest = devicePoint
                    device.focusMode = .autoFocus
                }
                if device.isExposurePointOfInterestSupported && device.isExposureModeSupported(.autoExpose) {
                    device.exposurePointOfInterest = devicePoint
                    device.exposureMode = .autoExpose
                }
                device.isSubjectAreaChangeMonitoringEnabled = true
                device.unlockForConfiguration()
            } catch {
                // Ignore lock errors
            }
        }
    }

    func capturePhoto() {
        let haptic = UIImpactFeedbackGenerator(style: .medium)
        haptic.impactOccurred()

        DispatchQueue.main.async {
            self.shutterFlashTrigger = true
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.11) {
                self.shutterFlashTrigger = false
            }
        }

        let selectedFlash = flashMode
        sessionQueue.async { [weak self] in
            guard let self, self.session.isRunning else { return }
            let settings = AVCapturePhotoSettings(format: [AVVideoCodecKey: AVVideoCodecType.jpeg])
            if self.photoOutput.supportedFlashModes.contains(selectedFlash) && !self.isUsingFrontCamera {
                settings.flashMode = selectedFlash
            }
            if let conn = self.photoOutput.connection(with: .video) {
                conn.videoOrientation = self.currentVideoOrientation()
                if self.isUsingFrontCamera && conn.isVideoMirroringSupported {
                    conn.isVideoMirrored = true
                }
            }
            self.photoOutput.capturePhoto(with: settings, delegate: self)
        }
    }

    private func currentVideoOrientation() -> AVCaptureVideoOrientation {
        switch UIDevice.current.orientation {
        case .landscapeLeft: return .landscapeRight
        case .landscapeRight: return .landscapeLeft
        case .portraitUpsideDown: return .portraitUpsideDown
        default: return .portrait
        }
    }
}

extension CameraService: AVCapturePhotoCaptureDelegate {
    func photoOutput(_ output: AVCapturePhotoOutput, didFinishProcessingPhoto photo: AVCapturePhoto, error: Error?) {
        guard error == nil, let rawData = photo.fileDataRepresentation() else { return }
        let compression = quality.jpegCompression

        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self else { return }
            guard let uiImage = UIImage(data: rawData) else { return }

            let upright = Self.normalizeOrientation(uiImage)
            let finalData = upright.jpegData(compressionQuality: compression) ?? rawData
            let thumb = Self.makeTinyThumbnail(upright, maxDimension: 120)

            DispatchQueue.main.async {
                self.onPhotoCaptured?(finalData, thumb)
            }
        }
    }

    private static func normalizeOrientation(_ image: UIImage) -> UIImage {
        if image.imageOrientation == .up { return image }
        let format = UIGraphicsImageRendererFormat()
        format.scale = 1.0
        format.opaque = true
        let renderer = UIGraphicsImageRenderer(size: image.size, format: format)
        return renderer.image { _ in
            image.draw(in: CGRect(origin: .zero, size: image.size))
        }
    }

    private static func makeTinyThumbnail(_ image: UIImage, maxDimension: CGFloat) -> UIImage {
        let ratio = min(maxDimension / image.size.width, maxDimension / image.size.height, 1.0)
        let size = CGSize(width: image.size.width * ratio, height: image.size.height * ratio)
        let renderer = UIGraphicsImageRenderer(size: size)
        return renderer.image { _ in
            image.draw(in: CGRect(origin: .zero, size: size))
        }
    }
}
