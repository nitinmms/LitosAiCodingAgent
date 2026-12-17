@preconcurrency import AVFoundation
import Foundation
import Speech
import UIKit
import UserNotifications

/// One line of the conversation as the Drive screen shows it.
struct TranscriptLine: Identifiable {
    let id = UUID()
    let at: Date
    let who: String
    let text: String
}

enum Page: Hashable { case pair, settings, files }

/// The app's one drive, shared by the screens, the audio and the steering-wheel buttons. (Android: DriveHost.cs)
/// Start → `DriveSession` runs until Stop. There is no foreground service on iOS: the microphone running in the
/// "audio" background mode keeps the app alive with the screen locked.
@MainActor
final class DriveHost: ObservableObject {
    nonisolated static let wakeModel = "hey_jarvis_v0.1.onnx"
    nonisolated static let wakeWordSpoken = "Hey Jarvis"

    let log = DriveLog()
    let car = CarWatcher()
    lazy var files = PhoneFiles(log: log.write)

    @Published private(set) var settings = VoiceSettings.load()
    @Published private(set) var pairing: PhonePairing?
    @Published private(set) var driving = false
    @Published private(set) var state: DriveState = .stopped
    @Published private(set) var pcOnline: Bool?
    @Published private(set) var pcLatency: Duration?
    @Published private(set) var carConnected = false
    @Published private(set) var carName: String?
    @Published private(set) var lastProblem: String?
    @Published private(set) var transcript: [TranscriptLine] = []
    @Published private(set) var micAllowed = true
    @Published private(set) var speechAllowed = true
    /// A screen to show (the file notification asks for Files); the root view navigates and clears it.
    @Published var pendingPage: Page?

    /// The settings for the audio code, which reads them off the main thread.
    private let currentSettings = Locked(VoiceSettings.load())
    private var detector: WakeWordDetector?
    private var session: DriveSession?
    private var driveTask: Task<Void, Never>?

    init() {
        pairing = PairingStore.load()
        car.onChange = { [weak self] in Task { @MainActor in self?.refreshCar() } }
        refreshCar()
        // A route that isn't mixable would stop the user's music the moment the app opens; set the waiting shape
        // (without activating it) so the car check sees the Bluetooth route.
        try? AVAudioSession.sharedInstance().setCategory(.playAndRecord, mode: .default,
                                                         options: [.mixWithOthers, .allowBluetoothA2DP, .defaultToSpeaker])
        car.refresh()
        let device = UIDevice.current
        log.write("--- app started. \(device.systemName) \(device.systemVersion), \(device.model). Paired: \(pairing != nil).")
        _ = files
        refreshPermissions()
    }

    private func refreshCar() {
        carConnected = car.connected
        carName = car.carName
    }

    // ---------- permissions ----------

    func refreshPermissions() {
        micAllowed = AVAudioApplication.shared.recordPermission != .denied
        speechAllowed = SFSpeechRecognizer.authorizationStatus() != .denied && SFSpeechRecognizer.authorizationStatus() != .restricted
    }

    /// Asks for the microphone, speech recognition and notifications, once each. True if listening can work.
    func requestPermissions() async -> Bool {
        let mic = await AVAudioApplication.requestRecordPermission()
        let speech = await withCheckedContinuation { continuation in
            SFSpeechRecognizer.requestAuthorization { continuation.resume(returning: $0) }
        }
        _ = try? await UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound])
        log.write("Permissions: microphone \(mic ? "allowed" : "denied"), speech recognition \(speech == .authorized ? "allowed" : "not allowed").")
        refreshPermissions()
        return mic && speech == .authorized
    }

    func openAppSettings() {
        if let url = URL(string: UIApplication.openSettingsURLString) { UIApplication.shared.open(url) }
    }

    // ---------- settings and pairing ----------

    func saveSettings(_ new: VoiceSettings) {
        settings = new
        currentSettings.value = new
        new.save()
    }

    func pair(_ new: PhonePairing) throws {
        try PairingStore.save(new)
        pairing = new
        pcOnline = nil
        log.write("Paired as \(new.deviceId), key \(new.maskedKeyId), region \(new.region).")
    }

    func unpair() {
        stopDrive()
        PairingStore.clear()
        pairing = nil
        pcOnline = nil
        log.write("Unpaired.")
    }

    // ---------- driving ----------

    func startDrive() {
        guard !driving, let pairing else { return }
        driving = true
        lastProblem = nil
        driveTask = Task { await runDrive(pairing) }
    }

    func stopDrive() { driveTask?.cancel() }

    /// The steering-wheel button or Talk/Interrupt on screen.
    func press() { session?.press() }

    private func runDrive(_ pairing: PhonePairing) async {
        let log = self.log
        let mic = MicEngine(log: log.write)
        var buttons: MediaButtons?
        var calls: CallWatcher?
        do {
            guard await requestPermissions() else {
                throw OrtError(message: "Voice Drive needs the microphone and speech recognition. Allow them in Settings.")
            }
            if detector == nil {
                detector = try await Task.detached { try WakeWordDetector.fromBundle(wakeModel: DriveHost.wakeModel) }.value
            }
            try AudioRoute.useWaiting(claimMediaButtons: settings.steeringWheelButtons)
            try mic.start()
            log.write("Audio route: \(AudioRoute.describe).")

            let current = currentSettings
            let io = IOSVoiceIo(mic: mic, detector: detector!, car: car, settings: { current.value }, log: log.write)
            let files = self.files
            let drive = DriveSession(queue: SqsPhoneQueue(pairing: pairing), io: io, settings: settings.driveSettings,
                                     deviceId: pairing.deviceId, log: log.write,
                                     onFile: { file in Task { @MainActor in files.offer(file) } })
            drive.onEvent = { [weak self] event in Task { @MainActor in self?.handle(event) } }
            session = drive
            files.announce = { drive.announce($0) }
            if settings.steeringWheelButtons {
                buttons = MediaButtons(press: { drive.press() }, log: log.write)
                buttons?.start()
            }
            calls = CallWatcher(started: { drive.callStarted() }, ended: { drive.callEnded() }, log: log.write)
            calls?.start()
            log.write("Drive started, session \(drive.sessionId).")
            await drive.run()
        } catch {
            lastProblem = describe(error)
            log.write("Drive failed: \(lastProblem!)")
        }
        files.announce = nil
        calls?.stop()
        buttons?.stop()
        mic.stop()
        try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation)
        session = nil
        driveTask = nil
        driving = false
        state = .stopped
        log.write("Drive stopped.")
    }

    private func handle(_ event: DriveEvent) {
        switch event.kind {
        case .state: if let new = event.state { state = new }
        case .pcOnline:
            pcOnline = true
            pcLatency = event.latency
        case .pcOffline: pcOnline = false
        case .you: add("You", event.text)
        case .litos: add("Litos", event.text)
        case .tool: add("Tool", event.text)
        case .notice: add("Phone", event.text)
        case .wakeWord: break
        }
    }

    private func add(_ who: String, _ text: String?) {
        guard let text, !isBlank(text) else { return }
        log.write("\(who): \(text)")
        transcript.append(TranscriptLine(at: Date(), who: who, text: text))
        if transcript.count > 100 { transcript.removeFirst(transcript.count - 100) }
    }

    /// The Settings screen's Test button: a ping through the running drive, or a one-off check.
    func testLink() async throws -> Duration? {
        guard let pairing else { throw OrtError(message: "Not paired.") }
        let latency: Duration?
        if let session {
            latency = await session.ping()
        } else {
            latency = try await LinkCheck.ping(queue: SqsPhoneQueue(pairing: pairing), deviceId: pairing.deviceId, timeout: .seconds(10))
        }
        pcOnline = latency != nil
        pcLatency = latency
        log.write(latency.map { "Test: the PC answered in \(Int($0.seconds * 1000)) ms." } ?? "Test: the PC didn't answer.")
        return latency
    }

    /// Settings' "Play a sample", on the phone's speaker.
    private let sampleSpeaker = Speaker()
    func playSample() {
        let current = settings
        Task { try? await sampleSpeaker.speak("March came to two thousand six hundred. That's about ten percent up on February.",
                                              language: current.language, rate: current.speechRate) }
    }
}

/// A value shared across threads.
final class Locked<Value>: @unchecked Sendable {
    private let lock = NSLock()
    private var stored: Value
    init(_ value: Value) { stored = value }
    var value: Value {
        get { lock.withLock { stored } }
        set { lock.withLock { stored = newValue } }
    }
}
