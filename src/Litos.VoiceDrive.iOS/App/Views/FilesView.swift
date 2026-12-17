import QuickLook
import SwiftUI

/// Files Litos sent (Android: Components/Pages/Files.razor).
struct FilesView: View {
    @EnvironmentObject var host: DriveHost
    @ObservedObject var files: PhoneFiles
    @State private var confirmDelete: String?
    @State private var preview: URL?

    var body: some View {
        Screen {
            if files.files.isEmpty {
                VStack(spacing: 12) {
                    Image(systemName: "tray").font(.system(size: 40)).foregroundStyle(Theme.muted)
                    Text("No files yet").font(.system(size: 22, weight: .semibold)).foregroundStyle(Theme.text)
                    Text("Ask Litos to send you a file while you drive, for example “make that a PDF and send it to my phone”. It lands here and in the Files app, under Voice Drive › Litos.")
                        .font(.system(size: 15)).foregroundStyle(Color(hex: 0xB4BBC5)).multilineTextAlignment(.center)
                }
                .frame(maxWidth: .infinity).padding(.top, 80)
            } else {
                Card(title: "\(files.files.count) file\(files.files.count == 1 ? "" : "s")") {
                    ForEach(Array(files.files.enumerated()), id: \.element.id) { index, file in
                        row(file, divider: index > 0)
                    }
                }
            }
        }
        .navigationTitle("Files from Litos")
        .navigationBarTitleDisplayMode(.inline)
        .quickLookPreview($preview)
    }

    private func row(_ file: ReceivedFile, divider: Bool) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            if divider { Theme.divider.frame(height: 1) }
            VStack(alignment: .leading, spacing: 3) {
                Text(file.name).font(.system(size: 15, weight: .medium)).foregroundStyle(Theme.text)
                Text(describe(file)).font(.system(size: 13)).foregroundStyle(Theme.muted)
            }
            .padding(.horizontal, 16)
            HStack(spacing: 10) {
                switch file.status {
                case .saved:
                    SmallButton(title: "Open") { preview = file.localPath.map { URL(fileURLWithPath: $0) } }
                    if let path = file.localPath {
                        ShareLink(item: URL(fileURLWithPath: path)) {
                            Text("Share").font(.system(size: 14, weight: .semibold)).foregroundStyle(Theme.text)
                                .padding(.horizontal, 14).frame(height: 44)
                                .background(Theme.field, in: RoundedRectangle(cornerRadius: 12))
                                .overlay(RoundedRectangle(cornerRadius: 12).stroke(Theme.border))
                        }
                    }
                    if confirmDelete == file.fileId {
                        SmallButton(title: "Delete for good", danger: true) { delete(file) }
                        SmallButton(title: "Keep") { confirmDelete = nil }
                    } else {
                        SmallButton(title: "Delete", danger: true) { confirmDelete = file.fileId }
                    }
                case .failed:
                    SmallButton(title: "Remove", danger: true) { delete(file) }
                case .downloading:
                    ProgressView().tint(Theme.amber)
                }
            }
            .padding(.horizontal, 16).padding(.bottom, 12)
        }
        .padding(.top, divider ? 0 : 4)
    }

    private func delete(_ file: ReceivedFile) {
        confirmDelete = nil
        files.delete(file.fileId)
    }

    private func describe(_ file: ReceivedFile) -> String {
        let when = file.receivedAt.formatted(.dateTime.day().month(.abbreviated).hour().minute())
        switch file.status {
        case .saved:
            return "\(ByteCountFormatter.string(fromByteCount: file.size, countStyle: .file)) · \(when) · also in the Files app"
        case .downloading:
            return file.problem == nil ? "Downloading… · \(when)" : "Waiting for signal to download · \(when)"
        case .failed:
            return "Couldn't download: \(file.problem ?? "unknown problem")"
        }
    }
}
