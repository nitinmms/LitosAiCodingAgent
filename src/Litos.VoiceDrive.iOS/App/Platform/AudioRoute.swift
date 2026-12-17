@preconcurrency import AVFoundation
import Foundation

/// The app's one audio session, in its two shapes (the iOS side of Android's AudioManager modes):
/// - waiting: the phone's own microphone, mixing with other audio, so car music keeps playing while the wake word is
///   listened for;
/// - car: voice-chat mode over the car's Bluetooth hands-free (HFP) link, which the car shows as a call, or the
///   phone's loudspeaker when there's no car (a desk test).
enum AudioRoute {
    static var session: AVAudioSession { .sharedInstance() }

    /// Waiting for the wake word. `claimMediaButtons` makes the session non-mixable so the steering-wheel buttons come
    /// to this app (iOS sends them to the "now playing" app), at the price of pausing music playing on the phone.
    static func useWaiting(claimMediaButtons: Bool) throws {
        var options: AVAudioSession.CategoryOptions = [.allowBluetoothA2DP, .defaultToSpeaker]
        if !claimMediaButtons { options.insert(.mixWithOthers) }
        try session.setCategory(.playAndRecord, mode: .default, options: options)
        try session.setActive(true)
        if let builtIn = session.availableInputs?.first(where: { $0.portType == .builtInMic }) {
            try? session.setPreferredInput(builtIn)
        }
    }

    /// Speaking and listening on the car. Returns the hands-free device's name, or nil when the phone's speaker is used.
    static func useCar() throws -> String? {
        try session.setCategory(.playAndRecord, mode: .voiceChat, options: [.allowBluetoothHFP, .defaultToSpeaker])
        try session.setActive(true)
        if let handsFree = session.availableInputs?.first(where: { $0.portType == .bluetoothHFP }) {
            try session.setPreferredInput(handsFree)
            return handsFree.portName
        }
        try? session.overrideOutputAudioPort(.speaker)
        return nil
    }

    static var isOnHandsFree: Bool {
        session.currentRoute.outputs.contains { $0.portType == .bluetoothHFP }
    }

    /// The route as one line for the drive log.
    static var describe: String {
        let route = session.currentRoute
        let inputs = route.inputs.map { "\($0.portName) (\($0.portType.rawValue))" }.joined(separator: ", ")
        let outputs = route.outputs.map { "\($0.portName) (\($0.portType.rawValue))" }.joined(separator: ", ")
        return "in: \(inputs.isEmpty ? "none" : inputs); out: \(outputs.isEmpty ? "none" : outputs)"
    }
}

/// The microphone, running for the whole drive. One AVAudioEngine with a tap on its input; whoever is listening (the
/// wake word or speech recognition) takes the buffers. Running it all the time is what keeps a backgrounded app
/// alive on iOS (the "audio" background mode), the way Android's microphone foreground service does. It is rebuilt
/// whenever the route changes (car on/off) or an interruption ends, since the input format can change with it.
final class MicEngine: @unchecked Sendable {
    typealias Consumer = (AVAudioPCMBuffer) -> Void

    private let lock = NSLock()
    private var engine: AVAudioEngine?
    private var consumer: Consumer?
    private var running = false
    private var observers: [NSObjectProtocol] = []
    private let log: (String) -> Void

    init(log: @escaping (String) -> Void) { self.log = log }

    func start() throws {
        lock.withLock { running = true }
        try rebuild()
        let center = NotificationCenter.default
        observers = [
            center.addObserver(forName: AVAudioSession.interruptionNotification, object: nil, queue: .main) { [weak self] note in
                self?.interrupted(note)
            },
            center.addObserver(forName: AVAudioSession.mediaServicesWereResetNotification, object: nil, queue: .main) { [weak self] _ in
                self?.log("Audio services were reset: restarting the microphone.")
                self?.restartSoon()
            },
        ]
    }

    func stop() {
        observers.forEach(NotificationCenter.default.removeObserver)
        observers = []
        let old: AVAudioEngine? = lock.withLock {
            running = false
            consumer = nil
            defer { engine = nil }
            return engine
        }
        teardown(old)
    }

    /// Who gets the microphone's buffers from now on; nil = nobody (they are dropped).
    func setConsumer(_ consumer: Consumer?) {
        lock.withLock { self.consumer = consumer }
    }

    /// After a route change: the old engine is stopped by iOS and its format may be stale.
    func restart() {
        guard lock.withLock({ running }) else { return }
        do {
            try rebuild()
        } catch {
            log("Microphone restart failed: \(describe(error)). Trying again shortly.")
            restartSoon()
        }
    }

    private func restartSoon() {
        DispatchQueue.main.asyncAfter(deadline: .now() + 1) { [weak self] in self?.restart() }
    }

    private func rebuild() throws {
        let old: AVAudioEngine? = lock.withLock {
            defer { engine = nil }
            return engine
        }
        teardown(old)

        let fresh = AVAudioEngine()
        let input = fresh.inputNode
        let format = input.outputFormat(forBus: 0)
        guard format.sampleRate > 0, format.channelCount > 0 else {
            throw OrtError(message: "No microphone is available (input format \(format)).")
        }
        input.installTap(onBus: 0, bufferSize: 2048, format: format) { [weak self] buffer, _ in
            guard let self else { return }
            let consumer = self.lock.withLock { self.consumer }
            consumer?(buffer)
        }
        NotificationCenter.default.addObserver(self, selector: #selector(configurationChanged),
                                               name: .AVAudioEngineConfigurationChange, object: fresh)
        fresh.prepare()
        try fresh.start()
        lock.withLock { engine = fresh }
    }

    private func teardown(_ old: AVAudioEngine?) {
        guard let old else { return }
        NotificationCenter.default.removeObserver(self, name: .AVAudioEngineConfigurationChange, object: old)
        old.inputNode.removeTap(onBus: 0)
        old.stop()
    }

    @objc private func configurationChanged(_ note: Notification) {
        DispatchQueue.main.async { [weak self] in self?.restart() }
    }

    private func interrupted(_ note: Notification) {
        guard let raw = note.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt,
              let type = AVAudioSession.InterruptionType(rawValue: raw) else { return }
        if type == .began {
            log("Audio interrupted (a call, Siri or an alarm).")
        } else {
            log("Audio interruption ended: restarting the microphone.")
            try? AudioRoute.session.setActive(true)
            restart()
        }
    }
}
