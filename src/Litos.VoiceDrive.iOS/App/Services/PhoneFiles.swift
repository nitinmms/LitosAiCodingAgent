import Foundation
import UserNotifications

enum ReceivedFileStatus: String, Codable { case downloading, saved, failed }

/// One file Litos sent, as the Files screen lists it. Kept in files.json in the app's data folder.
struct ReceivedFile: Codable, Identifiable, Equatable {
    var fileId: String
    var name: String
    var size: Int64
    var contentType: String?
    var url: String
    var expiresAt: Date
    var receivedAt: Date
    var status: ReceivedFileStatus
    /// The app's own copy (Application Support), which Open and Share use.
    var localPath: String?
    /// The copy in the app's Documents/Litos folder, which the Files app shows under On My iPhone › Voice Drive.
    var documentsPath: String?
    var problem: String?

    var id: String { fileId }
}

/// Files from Litos (docs/ReadMe_VoiceDrive.md §13.5): downloads each one from its pre-signed link, keeps a copy in the
/// app (for Open/Share) and one in Documents/Litos (visible in the Files app), posts a notification that opens the
/// Files screen, and has the drive say "I've saved … to your phone". A download that fails is retried until its link
/// expires, also after the app restarts. (Android: PhoneFiles.cs)
@MainActor
final class PhoneFiles: ObservableObject {
    private static let retryDelays: [Duration] = [.seconds(10), .seconds(30), .seconds(60), .seconds(300)]

    @Published private(set) var files: [ReceivedFile] = []
    private var inFlight: Set<String> = []
    private let log: (String) -> Void
    private let session: URLSession = {
        let config = URLSessionConfiguration.default
        config.timeoutIntervalForResource = 300
        return URLSession(configuration: config)
    }()

    /// Where the "saved" line is spoken; the running drive sets it, nil between drives.
    var announce: ((String) -> Void)?

    private static let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
    private static var indexURL: URL { support.appendingPathComponent("files.json") }
    private static var localFolder: URL { support.appendingPathComponent("received", isDirectory: true) }
    static var documentsFolder: URL {
        FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0].appendingPathComponent("Litos", isDirectory: true)
    }

    init(log: @escaping (String) -> Void) {
        self.log = log
        do {
            if let data = try? Data(contentsOf: Self.indexURL) {
                let decoder = JSONDecoder()
                decoder.dateDecodingStrategy = .iso8601
                files = try decoder.decode([ReceivedFile].self, from: data)
            }
        } catch {
            log("Files list unreadable, starting empty: \(error.localizedDescription)")
        }
        files.sort { $0.receivedAt > $1.receivedAt }
        for pending in files where pending.status == .downloading { start(pending.fileId) }
    }

    /// A `file` reply from the PC. A file already known (a resent message) is ignored.
    func offer(_ file: VoiceFile) {
        guard !files.contains(where: { $0.fileId == file.fileId }) else { return }
        files.insert(ReceivedFile(fileId: file.fileId, name: Self.safeName(file.name), size: file.size, contentType: file.contentType,
                                  url: file.url, expiresAt: file.expiresAt, receivedAt: Date(), status: .downloading), at: 0)
        saveIndex()
        start(file.fileId)
    }

    func delete(_ fileId: String) {
        guard let index = files.firstIndex(where: { $0.fileId == fileId }) else { return }
        let file = files.remove(at: index)
        saveIndex()
        for path in [file.localPath, file.documentsPath].compactMap({ $0 }) {
            try? FileManager.default.removeItem(atPath: path)
        }
    }

    private func start(_ fileId: String) {
        guard inFlight.insert(fileId).inserted else { return }
        Task { await download(fileId) }
    }

    private func download(_ fileId: String) async {
        defer { inFlight.remove(fileId) }
        var attempt = 0
        while let file = files.first(where: { $0.fileId == fileId }) { // gone = deleted meanwhile
            if Date() > file.expiresAt {
                update(fileId) { $0.status = .failed; $0.problem = "The link expired before it could be downloaded." }
                log("File \(file.name): link expired.")
                return
            }
            do {
                let local = try await fetch(file)
                let documents = copyToDocuments(file, local)
                update(fileId) {
                    $0.status = .saved
                    $0.localPath = local.path
                    $0.documentsPath = documents?.path
                    $0.problem = nil
                }
                let size = (try? FileManager.default.attributesOfItem(atPath: local.path)[.size] as? Int) ?? 0
                log("File \(file.name) saved (\(size) bytes).")
                notify(file)
                announce?(SpokenLines.fileSaved(file.name))
                return
            } catch {
                let delay = Self.retryDelays[min(attempt, Self.retryDelays.count - 1)]
                log("File \(file.name): download failed (\(describe(error))); retrying in \(Int(delay.seconds)) s.")
                update(fileId) { $0.problem = error.localizedDescription }
                attempt += 1
                try? await Task.sleep(for: delay)
            }
        }
    }

    private func fetch(_ file: ReceivedFile) async throws -> URL {
        guard let url = URL(string: file.url) else { throw URLError(.badURL) }
        let (temporary, response) = try await session.download(from: url)
        guard let http = response as? HTTPURLResponse, (200..<300).contains(http.statusCode) else {
            throw OrtError(message: "The server answered \((response as? HTTPURLResponse)?.statusCode ?? 0).")
        }
        let folder = Self.localFolder.appendingPathComponent(file.fileId, isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let target = folder.appendingPathComponent(file.name)
        try? FileManager.default.removeItem(at: target)
        try FileManager.default.moveItem(at: temporary, to: target)
        return target
    }

    /// A copy in Documents/Litos for the Files app. Nil if that fails; the app's copy is enough.
    private func copyToDocuments(_ file: ReceivedFile, _ local: URL) -> URL? {
        do {
            let folder = Self.documentsFolder
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            var target = folder.appendingPathComponent(file.name)
            let stem = (file.name as NSString).deletingPathExtension
            let ext = (file.name as NSString).pathExtension
            var n = 2
            while FileManager.default.fileExists(atPath: target.path) {
                target = folder.appendingPathComponent(ext.isEmpty ? "\(stem) (\(n))" : "\(stem) (\(n)).\(ext)")
                n += 1
            }
            try FileManager.default.copyItem(at: local, to: target)
            return target
        } catch {
            log("File \(file.name): copy to Files failed (\(error.localizedDescription)); kept in the app.")
            return nil
        }
    }

    private func notify(_ file: ReceivedFile) {
        let content = UNMutableNotificationContent()
        content.title = "Litos sent you a file"
        content.body = "\(file.name) is in the app's Files and in the Files app, under Voice Drive › Litos."
        content.userInfo = ["page": "files"]
        content.sound = .default
        UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: "file-" + file.fileId, content: content, trigger: nil))
    }

    private func update(_ fileId: String, _ change: (inout ReceivedFile) -> Void) {
        guard let index = files.firstIndex(where: { $0.fileId == fileId }) else { return }
        change(&files[index])
        saveIndex()
    }

    private func saveIndex() {
        try? FileManager.default.createDirectory(at: Self.support, withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        try? encoder.encode(files).write(to: Self.indexURL, options: .atomic)
    }

    /// Just the file name, with nothing that could climb out of the folder.
    static func safeName(_ name: String) -> String {
        var safe = (name.replacingOccurrences(of: "\\", with: "/") as NSString).lastPathComponent
        for bad in ["/", ":", "\0"] { safe = safe.replacingOccurrences(of: bad, with: "_") }
        safe = safe.trimmingCharacters(in: .whitespacesAndNewlines)
        return safe.isEmpty || safe == "." || safe == ".." ? "file" : safe
    }
}
