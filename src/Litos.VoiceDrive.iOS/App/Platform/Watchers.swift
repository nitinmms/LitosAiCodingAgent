@preconcurrency import AVFoundation
import CallKit
import Foundation
import MediaPlayer

/// Whether the phone is connected to the car, taken to mean: the audio route has a Bluetooth device (hands-free or
/// music) or CarPlay. A Bluetooth speaker or headset counts too, which is what a desk test uses. (Android: CarWatcher.cs)
final class CarWatcher: @unchecked Sendable {
    private let lock = NSLock()
    private var changed = Signal()
    private var observer: NSObjectProtocol?
    private(set) var connected = false
    private(set) var carName: String?
    var onChange: (() -> Void)?

    init() {
        observer = NotificationCenter.default.addObserver(forName: AVAudioSession.routeChangeNotification, object: nil,
                                                          queue: nil) { [weak self] _ in self?.refresh() }
        refresh()
    }

    deinit { observer.map(NotificationCenter.default.removeObserver) }

    func waitConnected() async throws {
        while true {
            let signal: Signal? = lock.withLock { connected ? nil : changed }
            guard let signal else { return }
            try await signal.wait()
        }
    }

    func waitDisconnected() async throws {
        while true {
            let signal: Signal? = lock.withLock { connected ? changed : nil }
            guard let signal else { return }
            try await signal.wait()
        }
    }

    func refresh() {
        let session = AVAudioSession.sharedInstance()
        let carTypes: [AVAudioSession.Port] = [.carAudio, .bluetoothHFP, .bluetoothA2DP, .bluetoothLE]
        let port = session.currentRoute.outputs.first { carTypes.contains($0.portType) }
            ?? session.availableInputs?.first { $0.portType == .bluetoothHFP }
        let isConnected = port != nil
        let name = port?.portName
        let previous: Signal? = lock.withLock {
            if isConnected == connected && name == carName { return nil }
            connected = isConnected
            carName = name
            defer { changed = Signal() }
            return changed
        }
        guard let previous else { return }
        previous.fire()
        onChange?()
    }
}

/// Notices phone calls (CallKit's call observer: cellular, FaceTime and VoIP calls; no permission needed), so the
/// drive gets out of the way: it stops talking and lets go of the car's hands-free link. (Android: CallWatcher.cs)
final class CallWatcher: NSObject, CXCallObserverDelegate {
    private let observer = CXCallObserver()
    private let started: () -> Void
    private let ended: () -> Void
    private let log: (String) -> Void
    private var inCall = false

    init(started: @escaping () -> Void, ended: @escaping () -> Void, log: @escaping (String) -> Void) {
        self.started = started
        self.ended = ended
        self.log = log
        super.init()
    }

    func start() {
        observer.setDelegate(self, queue: .main)
        log("Watching for calls.")
        update("a call already going on") // a drive started during a call
    }

    func stop() { observer.setDelegate(nil, queue: nil) }

    func callObserver(_ callObserver: CXCallObserver, callChanged call: CXCall) {
        let what = call.hasEnded ? "ended" : call.hasConnected ? "answered" : call.isOutgoing ? "dialling" : "ringing"
        log("Call \(what).")
        update("call \(what)")
    }

    private func update(_ why: String) {
        let call = observer.calls.contains { !$0.hasEnded }
        guard call != inCall else { return }
        inCall = call
        log(call ? "Phone call (\(why)): pausing Litos and letting go of the car." : "Phone call over.")
        call ? started() : ended()
    }
}

/// Steering-wheel buttons. iOS sends them to the "now playing" app, which this app is only while it holds a
/// non-mixable audio session (Settings: Steering-wheel buttons). Next, Previous and Play/Pause count as one press of
/// the Talk button; plain Play and Pause, which cars send by themselves when the hands-free link switches, are
/// claimed but ignored, as on Android (MediaButtons.cs).
final class MediaButtons {
    private let press: () -> Void
    private let log: (String) -> Void
    private var targets: [(MPRemoteCommand, Any)] = []

    init(press: @escaping () -> Void, log: @escaping (String) -> Void) {
        self.press = press
        self.log = log
    }

    func start() {
        let center = MPRemoteCommandCenter.shared()
        func talk(_ command: MPRemoteCommand, _ name: String) {
            command.isEnabled = true
            targets.append((command, command.addTarget { [weak self] _ in
                self?.log("Steering-wheel button: \(name).")
                self?.press()
                return .success
            }))
        }
        func ignore(_ command: MPRemoteCommand, _ name: String) {
            command.isEnabled = true
            targets.append((command, command.addTarget { [weak self] _ in
                self?.log("Ignored \(name) from the car.")
                return .success
            }))
        }
        talk(center.nextTrackCommand, "Next")
        talk(center.previousTrackCommand, "Previous")
        talk(center.togglePlayPauseCommand, "Play/Pause")
        ignore(center.playCommand, "Play")
        ignore(center.pauseCommand, "Pause")
        MPNowPlayingInfoCenter.default().nowPlayingInfo = [
            MPMediaItemPropertyTitle: "Voice Drive",
            MPMediaItemPropertyArtist: "Say “\(DriveHost.wakeWordSpoken)”",
            MPNowPlayingInfoPropertyPlaybackRate: 1.0,
        ]
        MPNowPlayingInfoCenter.default().playbackState = .playing
    }

    func stop() {
        targets.forEach { command, target in command.removeTarget(target) }
        targets = []
        MPNowPlayingInfoCenter.default().nowPlayingInfo = nil
        MPNowPlayingInfoCenter.default().playbackState = .stopped
    }
}
