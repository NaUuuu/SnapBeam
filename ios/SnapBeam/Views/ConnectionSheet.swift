import SwiftUI
import AVFoundation

struct ConnectionSheet: View {
    @ObservedObject var client: BeamClient
    @ObservedObject var discovery: DiscoveryService
    @Environment(\.dismiss) private var dismiss

    @State private var manualIp = ""
    @State private var manualPort = "27451"
    @State private var statusMessage: String?
    @State private var isConnectingManual = false
    @State private var showQrScanner = false

    init(client: BeamClient) {
        self.client = client
        self.discovery = client.discovery
    }

    var body: some View {
        NavigationStack {
            List {
                // Current Connection
                Section("当前连接状态") {
                    switch client.state {
                    case .connected(let host):
                        HStack {
                            Image(systemName: "checkmark.circle.fill")
                                .foregroundColor(.green)
                                .font(.title3)
                            VStack(alignment: .leading, spacing: 2) {
                                Text(host.name)
                                    .font(.headline)
                                Text("\(host.ip):\(host.port) · 已发送 \(client.sentCountThisSession) 张")
                                    .font(.caption)
                                    .foregroundColor(.secondary)
                            }
                            Spacer()
                            Button("重连") {
                                client.disconnectAndSearch()
                            }
                            .buttonStyle(.bordered)
                            .controlSize(.small)
                        }
                    case .connecting(let name):
                        HStack(spacing: 10) {
                            ProgressView()
                            Text("正在连接 \(name)...")
                        }
                    case .searching:
                        HStack(spacing: 10) {
                            ProgressView()
                            VStack(alignment: .leading, spacing: 2) {
                                Text("正在局域网自动搜索电脑...")
                                Text("离线时依然可拍照，照片将暂存并在连上电脑后自动上传清除")
                                    .font(.caption)
                                    .foregroundColor(.secondary)
                            }
                        }
                    }
                }

                // Offline Pending Upload Queue
                if client.pendingCount > 0 {
                    Section {
                        HStack {
                            Image(systemName: "tray.and.arrow.up.fill")
                                .foregroundColor(.orange)
                                .font(.title3)
                            VStack(alignment: .leading, spacing: 2) {
                                Text("暂存待传 \(client.pendingCount) 张照片")
                                    .font(.headline)
                                Text("仅临时保存在软件内（不进入相册），上传成功后自动删除")
                                    .font(.caption)
                                    .foregroundColor(.secondary)
                            }
                            Spacer()
                            if client.isDrainingQueue {
                                ProgressView()
                            }
                        }

                        Button {
                            client.retryPendingUploadsNow()
                        } label: {
                            Label("立即尝试连接并上传", systemImage: "arrow.clockwise")
                        }
                        .disabled(client.isDrainingQueue)

                        Button(role: .destructive) {
                            client.clearPendingUploads()
                        } label: {
                            Label("清空所有暂存照片", systemImage: "trash")
                        }
                    } header: {
                        Text("离线暂存队列")
                    }
                }

                // Auto-Discovered PCs
                Section {
                    if discovery.hosts.isEmpty {
                        Text("暂未发现其他局域网电脑")
                            .foregroundColor(.secondary)
                            .font(.subheadline)
                    } else {
                        ForEach(discovery.hosts) { host in
                            Button {
                                Task {
                                    await client.connect(to: host)
                                    dismiss()
                                }
                            } label: {
                                HStack {
                                    Image(systemName: "pc")
                                        .foregroundColor(.blue)
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text(host.name)
                                            .foregroundColor(.primary)
                                            .font(.body.weight(.medium))
                                        Text("\(host.ip):\(host.port)")
                                            .font(.caption)
                                            .foregroundColor(.secondary)
                                    }
                                    Spacer()
                                    if case .connected(let active) = client.state, active.id == host.id {
                                        Image(systemName: "checkmark")
                                            .foregroundColor(.green)
                                    }
                                }
                            }
                        }
                    }
                } header: {
                    HStack {
                        Text("局域网发现的电脑")
                        Spacer()
                        Button("刷新") {
                            discovery.sendUdpProbeBurst()
                        }
                        .font(.caption)
                    }
                }

                // QR Scan & Manual Fallback
                Section("扫码或手动连接") {
                    Button {
                        showQrScanner = true
                    } label: {
                        Label("扫描电脑端二维码配对", systemImage: "qrcode.viewfinder")
                    }

                    HStack {
                        TextField("电脑 IP (如 192.168.1.8)", text: $manualIp)
                            .keyboardType(.decimalPad)
                            .autocorrectionDisabled()
                        TextField("端口", text: $manualPort)
                            .keyboardType(.numberPad)
                            .frame(width: 72)
                    }

                    Button {
                        connectManually()
                    } label: {
                        HStack {
                            Spacer()
                            if isConnectingManual {
                                ProgressView()
                            } else {
                                Text("连接指定地址")
                                    .fontWeight(.semibold)
                            }
                            Spacer()
                        }
                    }
                    .disabled(manualIp.trimmingCharacters(in: .whitespaces).isEmpty || isConnectingManual)

                    if let msg = statusMessage {
                        Text(msg)
                            .font(.caption)
                            .foregroundColor(.orange)
                    }
                }
            }
            .navigationTitle("连接 Windows 电脑")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) {
                    Button("完成") { dismiss() }
                }
            }
            .sheet(isPresented: $showQrScanner) {
                QrScannerSheet { code in
                    showQrScanner = false
                    Task {
                        let ok = await client.connectFromQrPayload(code)
                        if ok {
                            dismiss()
                        } else {
                            statusMessage = "二维码无效或无法连接到该电脑"
                        }
                    }
                }
            }
        }
        .preferredColorScheme(.dark)
    }

    private func connectManually() {
        isConnectingManual = true
        statusMessage = nil
        let port = Int(manualPort) ?? 27451
        Task {
            let ok = await client.connectManually(ip: manualIp, port: port)
            isConnectingManual = false
            if ok {
                dismiss()
            } else {
                statusMessage = "无法连接到 \(manualIp):\(port)，请检查防火墙与同一 Wi-Fi"
            }
        }
    }
}

// MARK: - Lightweight Built-in QR Scanner

private struct QrScannerSheet: View {
    let onFound: (String) -> Void
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        NavigationStack {
            ZStack {
                QrCameraRepresentable(onFound: onFound)
                    .ignoresSafeArea()
                RoundedRectangle(cornerRadius: 18)
                    .stroke(Color.yellow, lineWidth: 2.5)
                    .frame(width: 240, height: 240)
            }
            .navigationTitle("扫描电脑端二维码")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .navigationBarLeading) {
                    Button("取消") { dismiss() }
                }
            }
        }
    }
}

private struct QrCameraRepresentable: UIViewControllerRepresentable {
    let onFound: (String) -> Void

    func makeUIViewController(context: Context) -> QrScannerVC {
        let vc = QrScannerVC()
        vc.onFound = onFound
        return vc
    }

    func updateUIViewController(_ uiViewController: QrScannerVC, context: Context) {}

    final class QrScannerVC: UIViewController, AVCaptureMetadataOutputObjectsDelegate {
        var onFound: ((String) -> Void)?
        private let session = AVCaptureSession()
        private var didEmit = false

        override func viewDidLoad() {
            super.viewDidLoad()
            view.backgroundColor = .black
            guard let device = AVCaptureDevice.default(for: .video),
                  let input = try? AVCaptureDeviceInput(device: device),
                  session.canAddInput(input) else { return }
            session.addInput(input)

            let output = AVCaptureMetadataOutput()
            if session.canAddOutput(output) {
                session.addOutput(output)
                output.setMetadataObjectsDelegate(self, queue: .main)
                output.metadataObjectTypes = [.qr]
            }

            let preview = AVCaptureVideoPreviewLayer(session: session)
            preview.frame = view.bounds
            preview.videoGravity = .resizeAspectFill
            view.layer.addSublayer(preview)

            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                self?.session.startRunning()
            }
        }

        override func viewWillDisappear(_ animated: Bool) {
            super.viewWillDisappear(animated)
            if session.isRunning { session.stopRunning() }
        }

        func metadataOutput(_ output: AVCaptureMetadataOutput, didOutput metadataObjects: [AVMetadataObject], from connection: AVCaptureConnection) {
            guard !didEmit,
                  let obj = metadataObjects.first as? AVMetadataMachineReadableCodeObject,
                  let value = obj.stringValue else { return }
            didEmit = true
            session.stopRunning()
            onFound?(value)
        }
    }
}
