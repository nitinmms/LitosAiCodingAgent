import Foundation
import XCTest
@testable import LitosVoiceDrive

/// The PC end of the queues, scripted: `respond` decides what comes back for each request.
/// Replies are delivered through a long-poll-like `receive()`. (tests/Litos.VoiceDrive.Core.Tests/Fakes.cs)
final class FakePhoneQueue: PhoneQueue, @unchecked Sendable {
    private let replies = Inbox<VoiceReply>()
    private let lock = NSLock()
    private var _sent: [VoiceRequest] = []
    private var _attempted: [VoiceRequest] = []
    private var _attempts = 0
    private var _respond: (VoiceRequest, FakePhoneQueue) async -> Void = { request, queue in
        queue.reply(request.turnId, VoiceReplyTypes.ack, 0)
        if request.type == VoiceRequestTypes.turn { queue.reply(request.turnId, VoiceReplyTypes.done, 1) }
    }

    /// Called for every successfully sent request; the default acks pings and answers turns with "done".
    var respond: (VoiceRequest, FakePhoneQueue) async -> Void {
        get { lock.withLock { _respond } }
        set { lock.withLock { _respond = newValue } }
    }

    /// Send attempts (1-based) that throw, as a dead mobile signal would.
    var failingAttempts: Set<Int> = []

    var sent: [VoiceRequest] { lock.withLock { _sent } }
    var turns: [VoiceRequest] { sent.filter { $0.type == VoiceRequestTypes.turn } }
    var attempts: Int { lock.withLock { _attempts } }
    /// Every send attempt, failed ones included.
    var attempted: [VoiceRequest] { lock.withLock { _attempted } }

    func reply(_ turnId: String, _ type: String, _ seq: Int, _ text: String? = nil) {
        replies.post(VoiceReply(type: type, turnId: turnId, seq: seq, text: text))
    }

    func reply(_ reply: VoiceReply) { replies.post(reply) }

    func send(_ request: VoiceRequest) async throws {
        let (attempt, failing): (Int, Bool) = lock.withLock {
            _attempts += 1
            _attempted.append(request)
            return (_attempts, failingAttempts.contains(_attempts))
        }
        _ = attempt
        await Task.yield()
        try Task.checkCancellation()
        if failing { throw URLError(.notConnectedToInternet) }
        lock.withLock { _sent.append(request) }
        let respond = self.respond
        Task { await respond(request, self) }
    }

    func receive() async throws -> [VoiceReply] {
        guard let first = try await replies.next() else { return [] }
        var batch = [first]
        while batch.count < 10, let more = replies.tryTake() { batch.append(more) }
        return batch
    }
}

/// Scripted ears and mouth. Everything said and done is recorded in `script`, in order.
final class FakeVoiceIo: VoiceIo, @unchecked Sendable {
    private let wakeWords = Inbox<Bool>()
    private let bargeIns = Inbox<Bool>()
    private let lock = NSLock()
    private var utterances: [String?] = []
    private var _script: [String] = []
    private var _carOn = false
    private var _wakeWaits = 0
    private var _wakeFailure: Error?
    private var _speakTime: Duration = .milliseconds(5)

    /// How long each spoken line takes.
    var speakTime: Duration {
        get { lock.withLock { _speakTime } }
        set { lock.withLock { _speakTime = newValue } }
    }

    var script: [String] { lock.withLock { _script } }
    var spoken: [String] { script.filter { $0.hasPrefix("say: ") }.map { String($0.dropFirst(5)) } }
    var carOn: Bool { lock.withLock { _carOn } }
    var wakeWaits: Int { lock.withLock { _wakeWaits } }

    /// The next waitForWakeWord throws this, as a microphone that won't open would.
    var wakeFailure: Error? {
        get { lock.withLock { _wakeFailure } }
        set { lock.withLock { _wakeFailure = newValue } }
    }

    func sayWakeWord() { wakeWords.post(true) }

    /// The wake word while a turn is running (barge-in).
    func sayWakeWordWhileLitosTalks() { bargeIns.post(true) }

    /// In `willHear`: that listen finds speech recognition can't start.
    static let broken = "<speech recognition broken>"

    /// What the next listen calls hear, in order; nil = silence. With none queued, it hears silence.
    func willHear(_ heard: String?...) { lock.withLock { utterances.append(contentsOf: heard) } }

    private func record(_ line: String) { lock.withLock { _script.append(line) } }

    func waitForWakeWord() async throws {
        let failure: Error? = lock.withLock {
            _wakeWaits += 1
            defer { _wakeFailure = nil }
            return _wakeFailure
        }
        if let failure { throw failure }
        _ = try await wakeWords.next()
        record("wake")
    }

    func listen(from: ListenFrom, startTimeout: Duration) async throws -> String? {
        lock.withLock { _hintsPerListen.append(_hints) }
        let next: String?? = lock.withLock { utterances.isEmpty ? .none : .some(utterances.removeFirst()) }
        if case let .some(heard) = next {
            if heard == Self.broken {
                record("listen \(from.rawValue): (broken)")
                throw SpeechUnavailable(reason: "test")
            }
            record("listen \(from.rawValue): \(heard ?? "(silence)")")
            if heard == nil { try await Task.sleep(for: startTimeout) }
            return heard
        }
        record("listen \(from.rawValue): (silence)")
        try await Task.sleep(for: startTimeout)
        return nil
    }

    func waitForBargeIn() async throws {
        _ = try await bargeIns.next()
        try Task.checkCancellation()
        record("barge-in")
    }

    func speak(_ text: String) async throws {
        record("say: " + text)
        do {
            try await Task.sleep(for: speakTime)
        } catch {
            record("speech cut off")
            throw error
        }
    }

    private var _hintsPerListen: [[String]] = []
    private var _hints: [String] = []
    /// The hints in force at each listen, in order.
    var hintsPerListen: [[String]] { lock.withLock { _hintsPerListen } }

    func useSpeechHints(_ hints: [String]) { lock.withLock { _hints = hints } }

    func useCarAudio() async throws {
        lock.withLock {
            if !_carOn { _script.append("car on") }
            _carOn = true
        }
    }

    func releaseCarAudio() {
        lock.withLock {
            if _carOn { _script.append("car off") }
            _carOn = false
        }
    }

    func playTone(_ tone: DriveTone) { record("tone " + tone.rawValue) }
}

enum Wait {
    static func until(_ what: String, timeout: Duration = .seconds(5), file: StaticString = #filePath, line: UInt = #line,
                      _ condition: () -> Bool) async throws {
        let clock = ContinuousClock()
        let deadline = clock.now + timeout
        while !condition() {
            if clock.now > deadline {
                XCTFail("Timed out waiting until " + what, file: file, line: line)
                throw TimeoutError()
            }
            try await Task.sleep(for: .milliseconds(5))
        }
    }
}
