import SwiftUI
import AVFoundation

struct CameraView: View {
    @ObservedObject var camera: CameraService
    @ObservedObject var client: BeamClient

    @State private var showConnectionSheet = false
    @State private var focusPoint: CGPoint?
    @State private var showFocusReticle = false
    @State private var pinchStartZoom: CGFloat = 1.0
    @State private var shutterPressed = false

    private let cameraYellow = Color(red: 1.0, green: 0.84, blue: 0.04)

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()

            if camera.authorizationDenied {
                cameraPermissionDeniedView
            } else {
                VStack(spacing: 0) {
                    topControlBar
                        .padding(.horizontal, 16)
                        .padding(.top, 8)
                        .padding(.bottom, 10)

                    // 4:3 Viewfinder Stage (authentic iPhone Camera framing)
                    GeometryReader { geo in
                        ZStack {
                            CameraPreviewRepresentable(
                                session: camera.session,
                                onTapToFocus: { viewPoint, devicePoint in
                                    camera.focusAndExpose(at: devicePoint)
                                    triggerFocusReticle(at: viewPoint)
                                }
                            )
                            .gesture(
                                MagnificationGesture()
                                    .onChanged { value in
                                        camera.applyPinchZoom(scale: value, startDisplayZoom: pinchStartZoom)
                                    }
                                    .onEnded { _ in
                                        pinchStartZoom = camera.currentDisplayZoom
                                    }
                            )

                            if camera.showGrid {
                                RuleOfThirdsGrid()
                                    .allowsHitTesting(false)
                            }

                            if showFocusReticle, let pt = focusPoint {
                                FocusReticleView(color: cameraYellow)
                                    .position(pt)
                                    .allowsHitTesting(false)
                            }

                            // Crisp shutter blink overlay
                            Color.black
                                .opacity(camera.shutterFlashTrigger ? 0.65 : 0.0)
                                .animation(.easeOut(duration: 0.1), value: camera.shutterFlashTrigger)
                                .allowsHitTesting(false)

                            // Floating Upload / Sent Feedback Pill
                            VStack {
                                uploadFeedbackBanner
                                    .padding(.top, 12)
                                Spacer()
                                if !camera.zoomPresets.isEmpty && !camera.isUsingFrontCamera {
                                    zoomPresetsBar
                                        .padding(.bottom, 14)
                                }
                            }
                        }
                        .frame(width: geo.size.width, height: geo.size.height)
                        .clipShape(RoundedRectangle(cornerRadius: 16, style: .continuous))
                    }
                    .padding(.horizontal, 2)

                    bottomShutterDeck
                        .padding(.horizontal, 24)
                        .padding(.top, 18)
                        .padding(.bottom, 22)
                }
            }
        }
        .preferredColorScheme(.dark)
        .sheet(isPresented: $showConnectionSheet) {
            ConnectionSheet(client: client)
        }
        .onChange(of: camera.currentDisplayZoom) { newVal in
            if pinchStartZoom == 0 { pinchStartZoom = newVal }
        }
    }

    // MARK: - Top Control Bar

    private var topControlBar: some View {
        HStack(spacing: 12) {
            // Flash Toggle
            Button {
                camera.cycleFlashMode()
            } label: {
                ZStack {
                    Circle()
                        .fill(Color.white.opacity(camera.flashMode == .on ? 0.2 : 0.1))
                        .frame(width: 36, height: 36)
                    Image(systemName: flashIconName)
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundColor(camera.flashMode == .on ? cameraYellow : .white)
                }
            }
            .disabled(camera.isUsingFrontCamera)
            .opacity(camera.isUsingFrontCamera ? 0.35 : 1.0)

            Spacer()

            // Live PC Connection Status Pill
            Button {
                showConnectionSheet = true
            } label: {
                HStack(spacing: 7) {
                    Circle()
                        .fill(connectionDotColor)
                        .frame(width: 8, height: 8)
                    Text(connectionTitle)
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundColor(.white)
                        .lineLimit(1)
                    Image(systemName: "chevron.down")
                        .font(.system(size: 10, weight: .bold))
                        .foregroundColor(.white.opacity(0.6))
                }
                .padding(.horizontal, 13)
                .padding(.vertical, 7)
                .background(
                    Capsule()
                        .fill(Color.white.opacity(0.13))
                        .overlay(
                            Capsule().stroke(connectionBorderColor, lineWidth: 1)
                        )
                )
            }

            Spacer()

            // Grid & Quality Controls
            HStack(spacing: 8) {
                Button {
                    withAnimation(.easeInOut(duration: 0.15)) {
                        camera.showGrid.toggle()
                    }
                } label: {
                    Image(systemName: "grid")
                        .font(.system(size: 14, weight: .medium))
                        .foregroundColor(camera.showGrid ? cameraYellow : .white.opacity(0.85))
                        .frame(width: 32, height: 32)
                        .background(Circle().fill(Color.white.opacity(0.1)))
                }

                Button {
                    camera.quality = (camera.quality == .high) ? .fast : .high
                } label: {
                    Text(camera.quality.rawValue)
                        .font(.system(size: 11, weight: .bold))
                        .foregroundColor(camera.quality == .high ? cameraYellow : .white)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 6)
                        .background(Capsule().fill(Color.white.opacity(0.12)))
                }
            }
        }
    }

    // MARK: - Zoom Presets Pill Bar (iPhone Camera Style)

    private var zoomPresetsBar: some View {
        HStack(spacing: 10) {
            ForEach(camera.zoomPresets) { preset in
                let isSelected = abs(camera.currentDisplayZoom - preset.displayFactor) < 0.18
                Button {
                    withAnimation(.spring(response: 0.25, dampingFraction: 0.8)) {
                        camera.selectZoomPreset(preset)
                        pinchStartZoom = preset.displayFactor
                    }
                } label: {
                    Text(isSelected ? "\(preset.label)×" : preset.label)
                        .font(.system(size: isSelected ? 12.5 : 11.5, weight: .bold))
                        .foregroundColor(isSelected ? cameraYellow : .white)
                        .frame(width: isSelected ? 38 : 32, height: isSelected ? 38 : 32)
                        .background(
                            Circle()
                                .fill(Color.black.opacity(isSelected ? 0.62 : 0.42))
                                .overlay(
                                    Circle().stroke(isSelected ? cameraYellow.opacity(0.85) : Color.white.opacity(0.15), lineWidth: 1)
                                )
                        )
                }
            }
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 5)
        .background(Capsule().fill(Color.black.opacity(0.32)))
    }

    // MARK: - Bottom Shutter Deck

    private var bottomShutterDeck: some View {
        VStack(spacing: 12) {
            Text(shutterHintText)
                .font(.system(size: 11, weight: .semibold))
                .tracking(0.5)
                .foregroundColor(client.pendingCount > 0 ? Color.orange : cameraYellow.opacity(0.92))
                .lineLimit(1)

            HStack {
                // Left: Volatile Session Status Thumbnail / Pending Queue Badge
                ZStack {
                    RoundedRectangle(cornerRadius: 10, style: .continuous)
                        .fill(Color.white.opacity(0.08))
                        .frame(width: 50, height: 50)
                        .overlay(
                            RoundedRectangle(cornerRadius: 10, style: .continuous)
                                .stroke(client.pendingCount > 0 ? Color.orange.opacity(0.75) : Color.white.opacity(0.16), lineWidth: client.pendingCount > 0 ? 1.5 : 1)
                        )

                    if let thumb = client.lastSentThumbnail {
                        Image(uiImage: thumb)
                            .resizable()
                            .scaledToFill()
                            .frame(width: 48, height: 48)
                            .clipShape(RoundedRectangle(cornerRadius: 9, style: .continuous))
                            .overlay(
                                Group {
                                    if client.pendingCount > 0 {
                                        Text("\(client.pendingCount)")
                                            .font(.system(size: 10, weight: .bold))
                                            .foregroundColor(.black)
                                            .padding(.horizontal, 5)
                                            .frame(minWidth: 19, minHeight: 19)
                                            .background(Capsule().fill(Color.orange))
                                            .offset(x: 16, y: -16)
                                    } else {
                                        ZStack {
                                            Circle()
                                                .fill(Color.green)
                                                .frame(width: 18, height: 18)
                                            Image(systemName: "checkmark")
                                                .font(.system(size: 10, weight: .bold))
                                                .foregroundColor(.white)
                                        }
                                        .offset(x: 16, y: -16)
                                    }
                                }
                            )
                    } else if client.pendingCount > 0 {
                        VStack(spacing: 2) {
                            Image(systemName: "tray.and.arrow.up.fill")
                                .font(.system(size: 15))
                                .foregroundColor(.orange)
                            Text("\(client.pendingCount)")
                                .font(.system(size: 10, weight: .bold))
                                .foregroundColor(.orange)
                        }
                    } else {
                        Image(systemName: "desktopcomputer")
                            .font(.system(size: 18))
                            .foregroundColor(.white.opacity(0.45))
                    }
                }
                .onTapGesture {
                    showConnectionSheet = true
                }

                Spacer()

                // Center: Iconic iPhone Shutter Button
                Button {
                    camera.capturePhoto()
                } label: {
                    ZStack {
                        Circle()
                            .stroke(Color.white, lineWidth: 4)
                            .frame(width: 76, height: 76)

                        Circle()
                            .fill(Color.white)
                            .frame(width: 63, height: 63)
                            .scaleEffect(shutterPressed ? 0.87 : 1.0)
                    }
                }
                .buttonStyle(ShutterPressStyle(isPressed: $shutterPressed))

                Spacer()

                // Right: Flip Camera Button
                Button {
                    camera.switchCamera()
                } label: {
                    ZStack {
                        Circle()
                            .fill(Color.white.opacity(0.14))
                            .frame(width: 50, height: 50)
                        Image(systemName: "arrow.triangle.2.circlepath")
                            .font(.system(size: 20, weight: .medium))
                            .foregroundColor(.white)
                    }
                }
            }
        }
    }

    // MARK: - Upload Feedback Toast

    @ViewBuilder
    private var uploadFeedbackBanner: some View {
        switch client.uploadFeedback {
        case .idle:
            if client.pendingCount > 0 {
                Button {
                    showConnectionSheet = true
                } label: {
                    HStack(spacing: 6) {
                        Image(systemName: "icloud.and.arrow.up")
                            .foregroundColor(.orange)
                        Text("待传 \(client.pendingCount) 张 · 连上电脑后自动上传并清除")
                            .font(.system(size: 12, weight: .semibold))
                            .foregroundColor(.white)
                    }
                    .padding(.horizontal, 13)
                    .padding(.vertical, 7)
                    .background(Capsule().fill(Color.black.opacity(0.72)))
                }
                .transition(.opacity)
            } else {
                EmptyView()
            }
        case .uploading(let count):
            HStack(spacing: 8) {
                ProgressView()
                    .tint(.white)
                    .scaleEffect(0.8)
                Text(count > 1 ? "正在极速传输 \(count) 张照片..." : "正在传输到电脑...")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundColor(.white)
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 8)
            .background(Capsule().fill(Color.black.opacity(0.72)))
            .transition(.opacity.combined(with: .move(edge: .top)))
        case .queued(let count):
            HStack(spacing: 6) {
                Image(systemName: "tray.and.arrow.up.fill")
                    .foregroundColor(.orange)
                Text("已暂存待传 (\(count) 张) · 连上电脑自动上传并清除")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundColor(.white)
            }
            .padding(.horizontal, 13)
            .padding(.vertical, 8)
            .background(Capsule().fill(Color.black.opacity(0.78)))
            .transition(.opacity.combined(with: .move(edge: .top)))
        case .sent(let msg):
            HStack(spacing: 6) {
                Image(systemName: "checkmark.circle.fill")
                    .foregroundColor(.green)
                Text(msg)
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundColor(.white)
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 8)
            .background(Capsule().fill(Color.black.opacity(0.75)))
            .transition(.opacity.combined(with: .move(edge: .top)))
        case .failed(let msg):
            HStack(spacing: 6) {
                Image(systemName: "exclamationmark.triangle.fill")
                    .foregroundColor(.orange)
                Text(msg)
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundColor(.white)
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 8)
            .background(Capsule().fill(Color.black.opacity(0.78)))
            .transition(.opacity.combined(with: .move(edge: .top)))
        }
    }

    private var cameraPermissionDeniedView: some View {
        VStack(spacing: 16) {
            Image(systemName: "camera.fill")
                .font(.system(size: 44))
                .foregroundColor(.gray)
            Text("需要相机权限")
                .font(.title3.bold())
                .foregroundColor(.white)
            Text("SnapBeam 仅使用相机拍照并直传到电脑，不会访问或保存到您的相册。")
                .font(.subheadline)
                .foregroundColor(.gray)
                .multilineTextAlignment(.center)
                .padding(.horizontal, 36)
            Button("前往设置开启") {
                if let url = URL(string: UIApplication.openSettingsURLString) {
                    UIApplication.shared.open(url)
                }
            }
            .buttonStyle(.borderedProminent)
        }
    }

    // MARK: - Helpers

    private var flashIconName: String {
        switch camera.flashMode {
        case .auto: return "bolt.badge.a.fill"
        case .on: return "bolt.fill"
        case .off: return "bolt.slash.fill"
        @unknown default: return "bolt.badge.a.fill"
        }
    }

    private var connectionDotColor: Color {
        switch client.state {
        case .connected: return .green
        case .connecting: return .yellow
        case .searching: return .orange
        }
    }

    private var connectionBorderColor: Color {
        switch client.state {
        case .connected: return Color.green.opacity(0.45)
        default: return Color.white.opacity(0.18)
        }
    }

    private var shutterHintText: String {
        if client.pendingCount > 0 {
            return client.isDrainingQueue
                ? "正在自动补传暂存照片 (\(client.pendingCount) 张)..."
                : "已暂存 \(client.pendingCount) 张 · 连上电脑后自动上传并清除"
        }
        switch client.state {
        case .connected:
            return "即拍即传电脑 · 本机不保存"
        case .connecting:
            return "正在秒连电脑 · 现可直接拍照"
        case .searching:
            return "离线也可拍照 · 暂存软件内待连上自动上传清除"
        }
    }

    private var connectionTitle: String {
        switch client.state {
        case .connected(let host): return host.name
        case .connecting(let name): return "连接 \(name)..."
        case .searching: return "搜索电脑中..."
        }
    }

    private func triggerFocusReticle(at point: CGPoint) {
        focusPoint = point
        showFocusReticle = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.1) {
            withAnimation(.easeOut(duration: 0.25)) {
                showFocusReticle = false
            }
        }
    }
}

// MARK: - Supporting UI Views

private struct ShutterPressStyle: ButtonStyle {
    @Binding var isPressed: Bool
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .onChange(of: configuration.isPressed) { newVal in
                withAnimation(.spring(response: 0.15, dampingFraction: 0.7)) {
                    isPressed = newVal
                }
            }
    }
}

private struct FocusReticleView: View {
    let color: Color
    @State private var scale: CGFloat = 1.35

    var body: some View {
        Rectangle()
            .stroke(color, lineWidth: 1.5)
            .frame(width: 74, height: 74)
            .scaleEffect(scale)
            .onAppear {
                withAnimation(.spring(response: 0.22, dampingFraction: 0.65)) {
                    scale = 1.0
                }
            }
    }
}

private struct RuleOfThirdsGrid: View {
    var body: some View {
        GeometryReader { geo in
            Path { path in
                let w = geo.size.width
                let h = geo.size.height
                path.move(to: CGPoint(x: w / 3, y: 0))
                path.addLine(to: CGPoint(x: w / 3, y: h))
                path.move(to: CGPoint(x: 2 * w / 3, y: 0))
                path.addLine(to: CGPoint(x: 2 * w / 3, y: h))
                path.move(to: CGPoint(x: 0, y: h / 3))
                path.addLine(to: CGPoint(x: w, y: h / 3))
                path.move(to: CGPoint(x: 0, y: 2 * h / 3))
                path.addLine(to: CGPoint(x: w, y: 2 * h / 3))
            }
            .stroke(Color.white.opacity(0.28), lineWidth: 0.7)
        }
    }
}

// MARK: - AVCaptureVideoPreviewLayer SwiftUI Bridge

private struct CameraPreviewRepresentable: UIViewRepresentable {
    let session: AVCaptureSession
    let onTapToFocus: (CGPoint, CGPoint) -> Void

    func makeUIView(context: Context) -> PreviewUIView {
        let view = PreviewUIView()
        view.videoPreviewLayer.session = session
        view.videoPreviewLayer.videoGravity = .resizeAspectFill
        view.onTapToFocus = onTapToFocus
        return view
    }

    func updateUIView(_ uiView: PreviewUIView, context: Context) {
        if uiView.videoPreviewLayer.session !== session {
            uiView.videoPreviewLayer.session = session
        }
    }

    final class PreviewUIView: UIView {
        var onTapToFocus: ((CGPoint, CGPoint) -> Void)?

        override class var layerClass: AnyClass {
            AVCaptureVideoPreviewLayer.self
        }

        var videoPreviewLayer: AVCaptureVideoPreviewLayer {
            layer as! AVCaptureVideoPreviewLayer
        }

        override init(frame: CGRect) {
            super.init(frame: frame)
            backgroundColor = .black
            let tap = UITapGestureRecognizer(target: self, action: #selector(handleTap(_:)))
            addGestureRecognizer(tap)
        }

        required init?(coder: NSCoder) {
            fatalError("init(coder:) has not been implemented")
        }

        @objc private func handleTap(_ gesture: UITapGestureRecognizer) {
            let viewPt = gesture.location(in: self)
            let devicePt = videoPreviewLayer.captureDevicePointConverted(fromLayerPoint: viewPt)
            onTapToFocus?(viewPt, devicePt)
        }
    }
}
