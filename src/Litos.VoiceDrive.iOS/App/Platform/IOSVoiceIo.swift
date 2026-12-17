@preconcurrency import AVFoundation
import Foundation

/// `VoiceIo` on iPhone (Android: AndroidVoiceIo.cs): openWakeWord on the phone mic while waiting; iOS speech
/// recognition for the question; iOS's own voice for answers, in voice-chat mode so it follows the car's
/// hands-free link when that is on.
final class IOSVoiceIo: VoiceIo, @unchecked Sendable {
    private let mic: MicEngine
    private let detector: WakeWordDetector
    private let car: CarWatcher
    private let settings: () -> VoiceSettings
    private let log: (String) -> Void
    private let speaker = Speaker()
    private let speech = SpeechListener()
    private let tones = Tones()
    private let lock = NSLock()
    private var carOn = false
    /// The iPhone's on-device recogniser failed to start in this drive (an incomplete or broken language asset),
    /// so later listens go straight to Apple's servers instead of failing once each time.
    private var onDeviceBroken = false
    private var speechHints: [String] = []

    init(mic: MicEngine, detector: WakeWordDetector, car: CarWatcher, settings: @escaping () -> VoiceSettings,
         log: @escaping (String) -> Void) {
        self.mic = mic
        self.detector = detector
        self.car = car
        self.settings = settings
        self.log = log
    }

    // ---------- waiting for the wake word ----------

    func waitForWakeWord() async throws {
        while true {
            let onlyInCar = settings().onlyInCar
            if onlyInCar && !car.connected {
                log("Waiting for the car to connect before listening.")
                try await car.waitConnected()
                log("Car connected: \(car.carName ?? "Bluetooth").")
            }

            let listener = WakeListener(detector: detector, threshold: settings().wakeThreshold, log: log)
            let car = self.car
            let mic = self.mic
            let heard = try await withThrowingTaskGroup(of: Bool.self) { group in
                group.addTask { try await listener.waitForWakeWord(mic: mic); return true }
                if onlyInCar { group.addTask { try await car.waitDisconnected(); return false } }
                defer { group.cancelAll() }
                return try await group.next()!
            }
            if heard { return }
            log("Car disconnected: stopped listening for the wake word.")
        }
    }

    // ---------- listening for the question ----------

    func useSpeechHints(_ hints: [String]) { lock.withLock { speechHints = hints } }

    /// One listen for a question. If recognition fails before any speech it is tried once more, quietly, rather than
    /// making the user start again (Android saw a "Client" error 4 s after the wake word in the 2026-12-16 car test).
    func listen(from: ListenFrom, startTimeout: Duration) async throws -> String? {
        let current = settings()
        let hints = lock.withLock { speechHints }
        func onDevice() -> Bool { current.onDeviceSpeech && !lock.withLock { onDeviceBroken } }
        var outcome = try await speech.listen(mic: mic, language: current.language, onDevice: onDevice(), quickEnd: current.quickEndOfSpeech, hints: hints, startTimeout: startTimeout)
        if case let .failed(error, spoke) = outcome {
            log("Speech recognition error: \(describe(error))")
            if !spoke {
                if onDevice() {
                    // The Simulator (and a phone mid-download) reports on-device recognition as supported while the
                    // language asset is incomplete (no mini.json), and every task then fails at once with "Failed to
                    // initialize recognizer". Use Apple's servers for the rest of the drive instead of asking again.
                    lock.withLock { onDeviceBroken = true }
                    log("On-device recognition didn't start; using Apple's servers for this drive.")
                }
                log("Listening again.")
                try await Task.sleep(for: .milliseconds(300))
                outcome = try await speech.listen(mic: mic, language: current.language, onDevice: onDevice(), quickEnd: current.quickEndOfSpeech, hints: hints, startTimeout: startTimeout)
                if case let .failed(again, spokeAgain) = outcome {
                    log("Speech recognition error again: \(describe(again))")
                    // Twice before any speech: recognition can't start, which the driver should hear about.
                    if !spokeAgain { throw SpeechUnavailable(reason: describe(again)) }
                }
            }
        }
        if case let .heard(text) = outcome, !isBlank(text) {
            log("Heard (\(from.rawValue)): \"\(text)\"")
            return text
        }
        log("Heard nothing (\(from.rawValue)).")
        return nil
    }

    // ---------- speaking ----------

    func speak(_ text: String) async throws {
        let current = settings()
        try await speaker.speak(text, language: current.language, rate: current.speechRate)
    }

    // ---------- car audio ----------

    func useCarAudio() async throws {
        let already: Bool = lock.withLock {
            defer { carOn = true }
            return carOn
        }
        if already { return }
        let device = try await MainActor.run { () throws -> String? in
            let device = try AudioRoute.useCar()
            mic.restart()
            return device
        }
        guard let device else {
            log("No hands-free device: using the phone's speaker.")
            return
        }
        // The switch completes a moment later; speaking before it clips the first words.
        let clock = ContinuousClock()
        let until = clock.now + .seconds(3)
        while !AudioRoute.isOnHandsFree && clock.now < until { try await Task.sleep(for: .milliseconds(50)) }
        try await Task.sleep(for: .milliseconds(300))
        log(AudioRoute.isOnHandsFree ? "Speaking through \(device)." : "\(device) didn't take the audio within 3 s; carrying on.")
    }

    func releaseCarAudio() {
        let wasOn: Bool = lock.withLock {
            defer { carOn = false }
            return carOn
        }
        guard wasOn else { return }
        speaker.stop()
        let claim = settings().steeringWheelButtons
        let mic = self.mic
        let log = self.log
        DispatchQueue.main.async {
            do {
                try AudioRoute.useWaiting(claimMediaButtons: claim)
            } catch {
                log("Couldn't switch back from the car: \(describe(error))")
            }
            mic.restart()
        }
    }

    func playTone(_ tone: DriveTone) { tones.play(tone) }

    // ---------- barge-in ----------

    /// The wake word while Litos is talking or working (docs/ReadMe_VoiceDriveConversation.md §5.4). The car's
    /// hands-free link is in voice-chat mode, which cancels most of Litos's own voice from the microphone, and Litos
    /// never says "Hey Jarvis" itself; a slightly higher threshold than usual keeps its echo from setting it off.
    func waitForBargeIn() async throws {
        let current = settings()
        guard current.interruptByVoice else {
            try await Signal().wait() // off: wait until the turn is over
            return
        }
        let threshold = min(current.wakeThreshold + Self.bargeInMargin, 0.9)
        try await WakeListener(detector: detector, threshold: threshold, log: log).waitForWakeWord(mic: mic)
    }

    private static let bargeInMargin: Float = 0.15
}
