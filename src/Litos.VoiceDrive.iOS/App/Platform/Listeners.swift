@preconcurrency import AVFoundation
import Foundation
import Speech

/// Runs openWakeWord on the microphone's buffers until it fires. Unlike speech recognition it makes no sound, needs no
/// network and keeps mixing with other audio (car music keeps playing). (Android: WakeListener.cs)
final class WakeListener: @unchecked Sendable {
    private static let nearMiss: Float = 0.25
    private let detector: WakeWordDetector
    private let threshold: Float
    private let log: (String) -> Void
    private let work = DispatchQueue(label: "litos.wake-word")
    private var converter: AVAudioConverter?
    private var pending: [Int16] = []
    private var done = false
    private var chunks = 0
    private var peak: Float = 0
    private var busy: TimeInterval = 0
    private var reportAt = Date().addingTimeInterval(60)
    private let target = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: Double(WakeWordDetector.sampleRate),
                                       channels: 1, interleaved: false)!

    init(detector: WakeWordDetector, threshold: Float, log: @escaping (String) -> Void) {
        self.detector = detector
        self.threshold = threshold
        self.log = log
    }

    /// Takes the microphone until the wake word is heard (returns) or the task is cancelled (throws).
    func waitForWakeWord(mic: MicEngine) async throws {
        try await work.asyncThrowing {
            try self.detector.reset()
            self.pending = []
            self.done = false
        }
        log(String(format: "Waiting for the wake word (threshold %.2f).", threshold))
        let heard = Signal()
        var failure: Error?
        mic.setConsumer { [weak self] buffer in
            guard let self else { return }
            let samples = self.convert(buffer)
            self.work.async {
                guard !self.done else { return }
                do {
                    if try self.feed(samples) {
                        self.done = true
                        heard.fire()
                    }
                } catch {
                    self.done = true
                    failure = error
                    heard.fire()
                }
            }
        }
        defer {
            mic.setConsumer(nil)
            work.sync { done = true }
        }
        try await heard.wait()
        if let failure = work.sync(execute: { failure }) { throw failure }
    }

    /// Resamples one microphone buffer to 16 kHz mono 16-bit.
    private func convert(_ buffer: AVAudioPCMBuffer) -> [Int16] {
        if converter == nil || converter?.inputFormat != buffer.format {
            converter = AVAudioConverter(from: buffer.format, to: target)
        }
        guard let converter else { return [] }
        let ratio = target.sampleRate / buffer.format.sampleRate
        let capacity = AVAudioFrameCount(Double(buffer.frameLength) * ratio) + 32
        guard let output = AVAudioPCMBuffer(pcmFormat: target, frameCapacity: capacity) else { return [] }
        var given = false
        var error: NSError?
        converter.convert(to: output, error: &error) { _, status in
            if given {
                status.pointee = .noDataNow
                return nil
            }
            given = true
            status.pointee = .haveData
            return buffer
        }
        guard error == nil, let data = output.int16ChannelData else { return [] }
        return Array(UnsafeBufferPointer(start: data[0], count: Int(output.frameLength)))
    }

    /// True once the wake word is heard. Runs on `work`.
    private func feed(_ samples: [Int16]) throws -> Bool {
        pending.append(contentsOf: samples)
        while pending.count >= WakeWordDetector.chunkSamples {
            let chunk = Array(pending.prefix(WakeWordDetector.chunkSamples))
            pending.removeFirst(WakeWordDetector.chunkSamples)
            let started = Date()
            let score = try detector.process(chunk)
            busy += Date().timeIntervalSince(started)
            chunks += 1
            peak = max(peak, score)
            if score >= threshold {
                log(String(format: "Wake word heard (score %.2f).", score))
                pending.removeAll()
                return true
            }
            if score >= Self.nearMiss { log(String(format: "Wake word near miss (score %.2f).", score)) }
            if Date() >= reportAt {
                log(String(format: "Wake-word engine: %.1f ms per 80 ms chunk, peak score %.2f in the last minute.",
                           busy * 1000 / Double(max(chunks, 1)), peak))
                chunks = 0
                peak = 0
                busy = 0
                reportAt = Date().addingTimeInterval(60)
            }
        }
        return false
    }
}

/// One question through iOS's own speech recognition (the Speech framework), fed from the drive's microphone.
/// iOS has no "end of speech" callback, so the question is taken as finished after a short silence.
final class SpeechListener: @unchecked Sendable {
    enum Outcome {
        case heard(String)
        case nothing
        /// Recognition failed; `spoke` says whether any words had been heard by then.
        case failed(Error, spoke: Bool)
    }

    // How long a pause ends the question: EndOfSpeech (0.8 s after a finished-looking sentence, else 1.4 s).
    /// A hard stop for one question.
    static let longest: TimeInterval = 30

    private let lock = NSLock()

    /// Listens once. Returns `.nothing` if nobody started speaking within `startTimeout`.
    func listen(mic: MicEngine, language: String, onDevice: Bool, quickEnd: Bool, hints: [String] = [],
                startTimeout: Duration) async throws -> Outcome {
        guard let recognizer = SFSpeechRecognizer(locale: Locale(identifier: language)), recognizer.isAvailable else {
            return .failed(OrtError(message: "Speech recognition for \(language) isn't available right now."), spoke: false)
        }
        let request = SFSpeechAudioBufferRecognitionRequest()
        request.shouldReportPartialResults = true
        request.taskHint = .dictation
        if onDevice && recognizer.supportsOnDeviceRecognition { request.requiresOnDeviceRecognition = true }
        request.addsPunctuation = false
        // Names from the conversation so far, e.g. "NIFT Raebareli" (iOS takes up to 100).
        if !hints.isEmpty { request.contextualStrings = Array(hints.prefix(100)) }

        let finished = Signal()
        var outcome: Outcome = .nothing
        var latest: String?
        var lastHeardAt: Date?
        let startedAt = Date()

        func finish(_ result: Outcome) {
            let first: Bool = lock.withLock {
                if finished.isFired { return false }
                outcome = result
                return true
            }
            if first { finished.fire() }
        }

        let task = recognizer.recognitionTask(with: request) { [lock] result, error in
            if let result {
                let text = result.bestTranscription.formattedString
                lock.withLock {
                    if !text.isEmpty {
                        latest = text
                        lastHeardAt = Date()
                    }
                }
                if result.isFinal { finish(text.isEmpty ? .nothing : .heard(text)) }
            } else if let error {
                let (spoke, text) = lock.withLock { (lastHeardAt != nil, latest) }
                if let text, !text.isEmpty {
                    finish(.heard(text))
                } else if [1110, 216, 301].contains((error as NSError).code)
                            || (error as NSError).localizedDescription.contains("Empty recognition") {
                    finish(.nothing) // "no speech detected" / cancelled
                } else {
                    finish(.failed(error, spoke: spoke))
                }
            }
        }
        mic.setConsumer { request.append($0) }

        // The clock: no speech within the start window, a pause after speech, or the hard stop.
        let window = startTimeout.seconds + 1 // a second for recognition to get going, as on Android
        let timer = Task { [lock] in
            while !Task.isCancelled && !finished.isFired {
                try? await Task.sleep(for: .milliseconds(100))
                let (heardAt, text) = lock.withLock { (lastHeardAt, latest) }
                let now = Date()
                if let heardAt {
                    let pause = EndOfSpeech.pause(after: text ?? "", quickEnabled: quickEnd)
                    if now.timeIntervalSince(heardAt) >= pause || now.timeIntervalSince(startedAt) >= Self.longest {
                        mic.setConsumer(nil)
                        request.endAudio()
                        // The final result normally follows within a moment; don't wait long for it.
                        try? await Task.sleep(for: .milliseconds(1500))
                        finish(text.map { .heard($0) } ?? .nothing)
                    }
                } else if now.timeIntervalSince(startedAt) >= window {
                    finish(.nothing)
                }
            }
        }

        defer {
            timer.cancel()
            mic.setConsumer(nil)
            task.cancel()
        }
        try await finished.wait()
        return lock.withLock { outcome }
    }
}

/// iOS's built-in voice (AVSpeechSynthesizer). It plays through the app's audio session, so it follows the car's
/// hands-free link when that is on.
final class Speaker: NSObject, AVSpeechSynthesizerDelegate, @unchecked Sendable {
    private let synthesizer = AVSpeechSynthesizer()
    private let lock = NSLock()
    private var waiting: [ObjectIdentifier: Signal] = [:]

    override init() {
        super.init()
        synthesizer.delegate = self
        synthesizer.usesApplicationAudioSession = true
    }

    func speak(_ text: String, language: String, rate: Float) async throws {
        let utterance = AVSpeechUtterance(string: text)
        utterance.voice = Self.voice(for: Self.spokenLanguage(for: text, configured: language))
        let base = AVSpeechUtteranceDefaultSpeechRate
        utterance.rate = min(max(base * rate, AVSpeechUtteranceMinimumSpeechRate), AVSpeechUtteranceMaximumSpeechRate)
        let done = Signal()
        lock.withLock { waiting[ObjectIdentifier(utterance)] = done }
        defer { lock.withLock { _ = waiting.removeValue(forKey: ObjectIdentifier(utterance)) } }
        synthesizer.speak(utterance)
        do {
            try await done.wait()
        } catch {
            synthesizer.stopSpeaking(at: .immediate)
            throw error
        }
    }

    func stop() { synthesizer.stopSpeaking(at: .immediate) }

    /// The language voice to speak one reply with. A reply with Devanagari (Hindi or Hinglish written the way the
    /// voice prompt asks) is spoken by the Hindi voice, which pronounces it and any English words in it properly;
    /// the configured English voice would read Devanagari or Romanised Hindi as gibberish.
    static func spokenLanguage(for text: String, configured: String) -> String {
        let hasDevanagari = text.unicodeScalars.contains { (0x0900...0x097F).contains($0.value) }
        return hasDevanagari ? "hi-IN" : configured
    }

    /// The best installed voice for the language: premium or enhanced if the user downloaded one.
    static func voice(for language: String) -> AVSpeechSynthesisVoice? {
        let matching = AVSpeechSynthesisVoice.speechVoices().filter { $0.language.caseInsensitiveCompare(language) == .orderedSame }
        return matching.max { $0.quality.rawValue < $1.quality.rawValue } ?? AVSpeechSynthesisVoice(language: language)
    }

    private func finished(_ utterance: AVSpeechUtterance) {
        lock.withLock { waiting[ObjectIdentifier(utterance)] }?.fire()
    }

    func speechSynthesizer(_ synthesizer: AVSpeechSynthesizer, didFinish utterance: AVSpeechUtterance) { finished(utterance) }
    func speechSynthesizer(_ synthesizer: AVSpeechSynthesizer, didCancel utterance: AVSpeechUtterance) { finished(utterance) }
}

/// The two short tones (Android used ToneGenerator's ack and double beep), made as WAV data and played through the
/// app's audio session.
final class Tones {
    private var player: AVAudioPlayer?
    private lazy var thinking = Self.wav(beeps: [(880, 0.15)])
    private lazy var stillWorking = Self.wav(beeps: [(660, 0.09), (0, 0.06), (660, 0.09)])
    /// Falling: something didn't work.
    private lazy var unavailable = Self.wav(beeps: [(523, 0.14), (0, 0.04), (392, 0.22)])

    func play(_ tone: DriveTone) {
        let data: Data
        switch tone {
        case .thinking: data = thinking
        case .stillWorking: data = stillWorking
        case .unavailable: data = unavailable
        }
        player = try? AVAudioPlayer(data: data)
        player?.volume = 0.6
        player?.play()
    }

    private static func wav(beeps: [(frequency: Double, seconds: Double)]) -> Data {
        let rate = 16000.0
        var samples: [Int16] = []
        for beep in beeps {
            let count = Int(rate * beep.seconds)
            for i in 0..<count {
                let fade = min(1, Double(min(i, count - i)) / (rate * 0.01)) // 10 ms fade in and out
                let value = beep.frequency == 0 ? 0 : sin(2 * .pi * beep.frequency * Double(i) / rate) * fade * 0.5
                samples.append(Int16(value * Double(Int16.max)))
            }
        }
        var data = Data()
        func put<T: FixedWidthInteger>(_ value: T) { withUnsafeBytes(of: value.littleEndian) { data.append(contentsOf: $0) } }
        let bytes = samples.count * 2
        data.append(contentsOf: Array("RIFF".utf8)); put(UInt32(36 + bytes))
        data.append(contentsOf: Array("WAVEfmt ".utf8)); put(UInt32(16)); put(UInt16(1)); put(UInt16(1))
        put(UInt32(rate)); put(UInt32(rate * 2)); put(UInt16(2)); put(UInt16(16))
        data.append(contentsOf: Array("data".utf8)); put(UInt32(bytes))
        samples.forEach { put($0) }
        return data
    }
}

extension DispatchQueue {
    func asyncThrowing(_ work: @escaping () throws -> Void) async throws {
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            self.async {
                do {
                    try work()
                    continuation.resume()
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }
}
