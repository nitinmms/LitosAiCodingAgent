import Foundation
import Security

/// The user's settings, kept in UserDefaults. (Android: VoiceSettings in AppState.cs)
struct VoiceSettings: Codable, Equatable {
    /// openWakeWord score needed to wake (0–1). Lower hears you over road noise but wakes by mistake more often.
    var wakeThreshold: Float = 0.5
    /// Seconds after an answer during which a follow-up needs no wake word; 0 = off.
    var followUpSeconds: Int = 8
    /// Speaking speed, 1 = normal.
    var speechRate: Float = 1.0
    /// BCP 47 tag for both speech recognition and the voice.
    var language: String = "en-IN"
    /// Only listen for the wake word while the phone is connected to the car over Bluetooth.
    var onlyInCar: Bool = true
    /// Recognise speech on the phone when iOS can (no network, nothing sent to Apple); otherwise Apple's servers.
    var onDeviceSpeech: Bool = true
    /// Take the steering-wheel buttons (iOS only sends them to the app playing audio; music on the phone pauses).
    var steeringWheelButtons: Bool = false
    /// End the question after a shorter pause when the sentence sounds finished (0.8 s instead of 1.4 s).
    var quickEndOfSpeech: Bool = true
    /// Say "Hey Jarvis" while Litos is talking to cut it off (barge-in).
    var interruptByVoice: Bool = true

    init() {}

    /// Missing keys keep their defaults, so settings saved by an older version still load.
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let d = VoiceSettings()
        wakeThreshold = try c.decodeIfPresent(Float.self, forKey: .wakeThreshold) ?? d.wakeThreshold
        followUpSeconds = try c.decodeIfPresent(Int.self, forKey: .followUpSeconds) ?? d.followUpSeconds
        speechRate = try c.decodeIfPresent(Float.self, forKey: .speechRate) ?? d.speechRate
        language = try c.decodeIfPresent(String.self, forKey: .language) ?? d.language
        onlyInCar = try c.decodeIfPresent(Bool.self, forKey: .onlyInCar) ?? d.onlyInCar
        onDeviceSpeech = try c.decodeIfPresent(Bool.self, forKey: .onDeviceSpeech) ?? d.onDeviceSpeech
        steeringWheelButtons = try c.decodeIfPresent(Bool.self, forKey: .steeringWheelButtons) ?? d.steeringWheelButtons
        quickEndOfSpeech = try c.decodeIfPresent(Bool.self, forKey: .quickEndOfSpeech) ?? d.quickEndOfSpeech
        interruptByVoice = try c.decodeIfPresent(Bool.self, forKey: .interruptByVoice) ?? d.interruptByVoice
    }

    var driveSettings: DriveSettings {
        var settings = DriveSettings()
        settings.followUpWindow = .seconds(followUpSeconds)
        return settings
    }

    private static let key = "voice-settings"

    static func load() -> VoiceSettings {
        guard let data = UserDefaults.standard.data(forKey: key) else { return VoiceSettings() }
        return (try? JSONDecoder().decode(VoiceSettings.self, from: data)) ?? VoiceSettings()
    }

    func save() {
        if let data = try? JSONEncoder().encode(self) { UserDefaults.standard.set(data, forKey: Self.key) }
    }
}

/// The pairing (with the phone's AWS key) in the Keychain, readable after the first unlock so a drive started before
/// the phone locks keeps working, and never copied to another device or a backup.
enum PairingStore {
    private static let service = "com.litos.voicedrive"
    private static let account = "pairing"

    private static var query: [String: Any] {
        [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service, kSecAttrAccount as String: account]
    }

    static func load() -> PhonePairing? {
        var search = query
        search[kSecReturnData as String] = true
        search[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: AnyObject?
        guard SecItemCopyMatching(search as CFDictionary, &result) == errSecSuccess, let data = result as? Data else { return nil }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        guard let pairing = try? decoder.decode(PhonePairing.self, from: data) else {
            clear() // unreadable: pair again
            return nil
        }
        return pairing
    }

    static func save(_ pairing: PhonePairing) throws {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        let data = try encoder.encode(pairing)
        clear()
        var item = query
        item[kSecValueData as String] = data
        item[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        let status = SecItemAdd(item as CFDictionary, nil)
        guard status == errSecSuccess else {
            throw OrtError(message: "The phone couldn't keep the pairing in its Keychain (error \(status)).")
        }
    }

    static func clear() {
        SecItemDelete(query as CFDictionary)
    }
}

/// A small rolling log file the user can share from Settings. Never holds the AWS secret. (Android: DriveLog)
final class DriveLog: @unchecked Sendable {
    private let lock = NSLock()
    let fileURL: URL = {
        let folder = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder.appendingPathComponent("drive.log")
    }()
    private let stamp: DateFormatter = {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyy-MM-dd HH:mm:ss.SSS"
        return formatter
    }()

    func write(_ message: String) {
        lock.lock()
        defer { lock.unlock() }
        let line = "\(stamp.string(from: Date()))  \(message)\n"
        print(line, terminator: "")
        let manager = FileManager.default
        if let size = (try? manager.attributesOfItem(atPath: fileURL.path)[.size] as? Int), size > 2_000_000,
           let data = try? Data(contentsOf: fileURL) {
            try? data.suffix(1_000_000).write(to: fileURL)
        }
        if let handle = try? FileHandle(forWritingTo: fileURL) {
            handle.seekToEndOfFile()
            handle.write(Data(line.utf8))
            try? handle.close()
        } else {
            try? Data(line.utf8).write(to: fileURL)
        }
    }
}
