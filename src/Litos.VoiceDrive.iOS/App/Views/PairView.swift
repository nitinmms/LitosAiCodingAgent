import AVFoundation
import CoreImage
import PhotosUI
import SwiftUI
import UniformTypeIdentifiers

/// Pairing with the PC (Android: Components/Pages/Pair.razor). Scans the QR code on Litos.Api's Voice page. The code
/// can also be read from a photo or screenshot of it, which is how the iOS Simulator (no camera) is paired: drag a
/// screenshot of the code onto the Simulator to put it in Photos.
struct PairView: View {
    @EnvironmentObject var host: DriveHost
    @Binding var path: [Page]
    @State private var scanning = false
    @State private var busy = false
    @State private var message: String?
    @State private var ok = false
    @State private var photo: PhotosPickerItem?
    @State private var pickingFile = false

    var body: some View {
        Screen {
            VStack(alignment: .leading, spacing: 8) {
                step(1, "On your PC, open the Litos admin page and go to **Voice**.")
                step(2, "Under **Pair a phone**, type a name, paste the phone's AWS access key id and secret, and press **Create pairing code**.")
                step(3, "Tap **Scan the code** below and point the camera at it.")
            }
            BigButton(title: busy ? "Checking…" : "Scan the code", primary: true, disabled: busy) { scanning = true }
            PhotosPicker(selection: $photo, matching: .images) {
                Text("Read the code from a photo").font(.system(size: 14, weight: .semibold)).foregroundStyle(Theme.text)
                    .padding(.horizontal, 14).frame(height: 44)
                    .background(Theme.field, in: RoundedRectangle(cornerRadius: 12))
                    .overlay(RoundedRectangle(cornerRadius: 12).stroke(Theme.border))
            }
            .disabled(busy)
            .onChange(of: photo) { _, item in
                guard let item else { return }
                photo = nil
                Task {
                    let data = try? await item.loadTransferable(type: Data.self)
                    await readPhoto(data)
                }
            }
            Button {
                pickingFile = true
            } label: {
                Text("Read the code from a file").font(.system(size: 14, weight: .semibold)).foregroundStyle(Theme.text)
                    .padding(.horizontal, 14).frame(height: 44)
                    .background(Theme.field, in: RoundedRectangle(cornerRadius: 12))
                    .overlay(RoundedRectangle(cornerRadius: 12).stroke(Theme.border))
            }
            .buttonStyle(.plain)
            .disabled(busy)
            .fileImporter(isPresented: $pickingFile, allowedContentTypes: [.image]) { result in
                guard case let .success(url) = result else { return }
                let scoped = url.startAccessingSecurityScopedResource()
                defer { if scoped { url.stopAccessingSecurityScopedResource() } }
                let data = try? Data(contentsOf: url)
                Task { await readPhoto(data) }
            }
            if let message {
                Text(message).font(.system(size: 14)).foregroundStyle(ok ? Theme.good : Theme.bad)
                    .padding(.horizontal, 16).padding(.vertical, 14)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(Theme.surface, in: RoundedRectangle(cornerRadius: 16))
            }
            Text("The code holds the two queue addresses and this phone's own AWS key. The key is kept in the iPhone's Keychain and never on the PC. A screenshot of the code holds the key too: delete it once paired.")
                .font(.system(size: 13)).foregroundStyle(Theme.muted)
                .padding(.horizontal, 16).padding(.vertical, 14)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(Theme.surface, in: RoundedRectangle(cornerRadius: 16))
        }
        .navigationTitle("Pair with your PC")
        .navigationBarTitleDisplayMode(.inline)
        .fullScreenCover(isPresented: $scanning) {
            QRScanView { text in
                scanning = false
                if let text { Task { await pair(text) } }
            }
        }
    }

    /// Reads the code from picture bytes chosen in Photos or in Files.
    private func readPhoto(_ data: Data?) async {
        guard let text = data.flatMap(Self.qrText) else {
            ok = false
            message = "No QR code found in that picture. Take a sharper screenshot of the code on the PC's Voice page."
            return
        }
        await pair(text)
    }

    /// The text of the first QR code in a picture.
    static func qrText(_ data: Data) -> String? {
        guard let image = CIImage(data: data),
              let detector = CIDetector(ofType: CIDetectorTypeQRCode, context: nil, options: [CIDetectorAccuracy: CIDetectorAccuracyHigh])
        else { return nil }
        return detector.features(in: image).compactMap { ($0 as? CIQRCodeFeature)?.messageString }.first
    }

    private func step(_ n: Int, _ text: LocalizedStringKey) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text("\(n).").foregroundStyle(Theme.muted)
            Text(text).foregroundStyle(Theme.soft)
        }
        .font(.system(size: 15))
    }

    private func pair(_ text: String?) async {
        message = nil
        switch PhonePairing.fromQrText(text) {
        case let .failure(problem):
            ok = false
            message = problem.text
        case let .success(pairing):
            busy = true
            defer { busy = false }
            do {
                try host.pair(pairing)
                let latency = try await host.testLink()
                ok = latency != nil
                message = latency.map { String(format: "Paired. Your PC answered in %.1f s.", $0.seconds) }
                    ?? "Paired, but your PC didn't answer yet. Check Litos is running with Voice enabled, then use Test in Settings."
            } catch {
                ok = false
                message = "Paired, but AWS refused the phone's key: \(error.localizedDescription)"
            }
            if ok {
                try? await Task.sleep(for: .milliseconds(1500))
                path.removeAll()
            }
        }
    }
}

/// A full-screen camera that returns the first QR code it reads, or nil if the user backs out.
struct QRScanView: View {
    let done: (String?) -> Void
    @State private var denied = false

    var body: some View {
        ZStack(alignment: .bottom) {
            Theme.background.ignoresSafeArea()
            if denied {
                Text("Voice Drive can't use the camera. Allow it in Settings › Voice Drive, or read the code from a photo instead.")
                    .foregroundStyle(Theme.soft).multilineTextAlignment(.center).padding(32)
                    .frame(maxHeight: .infinity)
            } else {
                CameraScanner(found: { done($0) }).ignoresSafeArea()
            }
            VStack(spacing: 12) {
                Text("Point the camera at the code on the PC's Voice page.")
                    .font(.system(size: 15)).foregroundStyle(Theme.soft)
                    .padding(12).background(.black.opacity(0.55), in: RoundedRectangle(cornerRadius: 12))
                BigButton(title: "Cancel") { done(nil) }
            }
            .padding(16)
        }
        .task {
            switch AVCaptureDevice.authorizationStatus(for: .video) {
            case .notDetermined: denied = !(await AVCaptureDevice.requestAccess(for: .video))
            case .authorized: denied = false
            default: denied = true
            }
        }
    }
}

private struct CameraScanner: UIViewControllerRepresentable {
    let found: (String) -> Void

    func makeUIViewController(context: Context) -> ScannerController {
        let controller = ScannerController()
        controller.found = found
        return controller
    }

    func updateUIViewController(_ controller: ScannerController, context: Context) {}

    final class ScannerController: UIViewController, AVCaptureMetadataOutputObjectsDelegate {
        var found: ((String) -> Void)?
        private let session = AVCaptureSession()
        private var reported = false

        override func viewDidLoad() {
            super.viewDidLoad()
            view.backgroundColor = .black
            guard let camera = AVCaptureDevice.default(for: .video),
                  let input = try? AVCaptureDeviceInput(device: camera), session.canAddInput(input) else { return }
            session.addInput(input)
            let output = AVCaptureMetadataOutput()
            guard session.canAddOutput(output) else { return }
            session.addOutput(output)
            output.setMetadataObjectsDelegate(self, queue: .main)
            output.metadataObjectTypes = [.qr]
            let preview = AVCaptureVideoPreviewLayer(session: session)
            preview.videoGravity = .resizeAspectFill
            preview.frame = view.layer.bounds
            view.layer.addSublayer(preview)
            DispatchQueue.global(qos: .userInitiated).async { [session] in session.startRunning() }
        }

        override func viewDidLayoutSubviews() {
            super.viewDidLayoutSubviews()
            view.layer.sublayers?.forEach { $0.frame = view.layer.bounds }
        }

        override func viewWillDisappear(_ animated: Bool) {
            super.viewWillDisappear(animated)
            DispatchQueue.global(qos: .userInitiated).async { [session] in session.stopRunning() }
        }

        func metadataOutput(_ output: AVCaptureMetadataOutput, didOutput objects: [AVMetadataObject], from connection: AVCaptureConnection) {
            guard !reported, let text = (objects.first as? AVMetadataMachineReadableCodeObject)?.stringValue, !text.isEmpty else { return }
            reported = true
            UINotificationFeedbackGenerator().notificationOccurred(.success)
            found?(text)
        }
    }
}
