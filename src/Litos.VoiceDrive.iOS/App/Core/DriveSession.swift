import Foundation

/// One drive: from Start to Stop. Waits for the wake word (or the Talk button), takes the question, sends it to the PC
/// and speaks the replies as they arrive, then listens for follow-ups before going back to waiting. A port of
/// Litos.VoiceDrive.Core/Drive/DriveSession.cs: all timing rules of docs/ReadMe_VoiceDrive.md §5 live here; the audio
/// is behind `VoiceIo`.
///
/// Cancellation maps onto Swift tasks: the task running `run()` is the drive (cancel it to stop); each conversation
/// runs in its own task, which a phone call cancels; each turn runs in its own task, which the Talk/Interrupt button
/// cancels.
final class DriveSession: @unchecked Sendable {
    private enum Trigger { case wakeWord, button, announcement }
    private enum TurnOutcome { case answered, interrupted, failed }

    private let queue: PhoneQueue
    private let io: VoiceIo
    private let settings: DriveSettings
    private let deviceId: String
    private let log: (String) -> Void
    private let onFile: ((VoiceFile) -> Void)?
    private let clock = ContinuousClock()

    private let lock = NSLock()
    private var announcements: [String] = []
    private var inboxes: [String: Inbox<VoiceReply>] = [:]
    private var buttonWhileWaiting = Signal()
    private var announced = Signal()
    private var turnTask: Task<TurnOutcome, Error>?
    private var conversationTask: Task<Void, Error>?
    private var onCall = false
    private var callEndedSignal = Signal()
    private var driveStopping = false
    private var state: DriveState = .stopped
    /// The current question is in Hindi or Hinglish: the phone's own fillers follow.
    private var hindi = false
    private var lineTurn = 0
    /// The driver has been told speech recognition isn't working; until a listen works again, a tone will do.
    private var speechBrokenSaid = false
    /// Names from Litos's answers, for the recogniser.
    private let hints = SpeechHints()

    /// A new session per drive (§6): the PC keeps one transcript per session.
    let sessionId: String

    /// Raised on whatever thread the change happened on.
    var onEvent: ((DriveEvent) -> Void)?

    /// - Parameter onFile: called (on the polling task; must not block) for every `file` reply: a file Litos sent to
    ///   the phone. Files belong to no turn, so they are handed over whenever they arrive.
    init(queue: PhoneQueue, io: VoiceIo, settings: DriveSettings, deviceId: String,
         log: @escaping (String) -> Void = { _ in }, onFile: ((VoiceFile) -> Void)? = nil) {
        self.queue = queue
        self.io = io
        self.settings = settings
        self.deviceId = deviceId
        self.log = log
        self.onFile = onFile
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = TimeZone(identifier: "UTC")
        formatter.dateFormat = "yyyyMMdd-HHmmss"
        sessionId = "drive-" + formatter.string(from: Date()) + "-" + newId().prefix(6)
    }

    var currentState: DriveState { lock.withLock { state } }

    /// True between `callStarted()` and `callEnded()`.
    var isOnCall: Bool { lock.withLock { onCall } }

    /// Something the phone should say on its own at the next quiet moment, e.g. "I've saved … to your phone": straight
    /// away while waiting for the wake word, after the current answer during a conversation, and after a phone call.
    func announce(_ text: String) {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        let signal: Signal = lock.withLock {
            announcements.append(text)
            return announced
        }
        signal.fire()
    }

    /// The steering-wheel button or the screen's Talk/Interrupt button. While waiting: start listening, as if the wake
    /// word had been said. While sending, working or speaking: stop, cancel the turn on the PC and listen.
    /// Ignored while already listening.
    func press() {
        lock.lock()
        let current = state
        let button = buttonWhileWaiting
        let turn = turnTask
        lock.unlock()
        switch current {
        case .waiting: button.fire()
        case .sending, .working, .speaking: turn?.cancel()
        default: break
        }
    }

    /// A phone call is ringing or in progress. Whatever the drive was doing stops at once: speech and listening are
    /// cut, the PC is told to cancel the turn, and the car's hands-free link is let go so the call can have it.
    /// Nothing listens, not even for the wake word, until `callEnded()`. A repeat call is a no-op.
    func callStarted() {
        let (isNew, conversation): (Bool, Task<Void, Error>?) = lock.withLock {
            if onCall { return (false, nil) }
            onCall = true
            callEndedSignal = Signal()
            return (true, conversationTask)
        }
        guard isNew else { return }
        conversation?.cancel()
        log("Phone call: Litos paused.")
    }

    /// The call is over: back to waiting for the wake word. A no-op if no call was going on.
    func callEnded() {
        let ended: Signal? = lock.withLock {
            if !onCall { return nil }
            onCall = false
            return callEndedSignal
        }
        guard let ended else { return }
        log("Phone call ended: waiting for the wake word again.")
        ended.fire()
    }

    /// Runs the drive until the task running it is cancelled.
    func run() async {
        await withTaskCancellationHandler {
            await runLoop()
        } onCancel: {
            lock.withLock { driveStopping = true }
        }
    }

    private func runLoop() async {
        let poller = Task { await self.poll() }
        let openingPing = Task { _ = await self.ping() }
        while !Task.isCancelled {
            setState(.waiting)
            do {
                try await waitWhileOnCall()
            } catch {
                break // the drive was stopped during a call
            }
            let conversation = Task<Void, Error> {
                let trigger = try await self.waitForTrigger()
                try await self.converse(trigger)
            }
            lock.withLock {
                conversationTask = conversation
                if onCall { conversation.cancel() } // a call that began just now
            }
            do {
                try await withTaskCancellationHandler {
                    try await conversation.value
                } onCancel: {
                    conversation.cancel()
                }
            } catch {
                if Task.isCancelled {
                    lock.withLock { conversationTask = nil }
                    break
                }
                if !conversation.isCancelled {
                    // One broken exchange, or a microphone that wouldn't open, must not end the drive.
                    log("Conversation failed: \(describe(error))")
                    try? await Task.sleep(for: settings.pollRetryDelay)
                }
                // else: a phone call cut in; the loop now waits for it to end.
            }
            lock.withLock { conversationTask = nil }
        }
        poller.cancel()
        openingPing.cancel()
        io.releaseCarAudio()
        _ = await poller.value
        setState(.stopped)
    }

    /// Sends a ping and waits for its ack; raises pcOnline/pcOffline. Needs `run()` running (it reads the replies).
    func ping() async -> Duration? {
        let turnId = newId()
        let inbox = openInbox(turnId)
        defer { closeInbox(turnId) }
        do {
            let start = clock.now
            let request = VoiceRequest.ping(deviceId: deviceId, sessionId: sessionId, turnId: turnId)
            guard try await withTimeout(settings.sendAttempt, { try await self.queue.send(request) }) != nil else {
                throw TimeoutError()
            }
            guard try await inbox.next(timeout: settings.pingTimeout) != nil else {
                raise(.pcOffline)
                return nil
            }
            let elapsed = clock.now - start
            raise(.pcOnline, latency: elapsed)
            return elapsed
        } catch {
            if Task.isCancelled { return nil }
            log("Ping failed: \(describe(error))")
            raise(.pcOffline)
            return nil
        }
    }

    private func waitWhileOnCall() async throws {
        let ended: Signal? = lock.withLock { onCall ? callEndedSignal : nil }
        guard let ended else { return }
        raise(.notice, SpokenLines.pausedForCall)
        try await ended.wait()
    }

    private func waitForTrigger() async throws -> Trigger {
        let (button, announcedSignal, pending): (Signal, Signal, Bool) = lock.withLock {
            // A press or an announcement signal left over from before is not a new trigger.
            if buttonWhileWaiting.isFired { buttonWhileWaiting = Signal() }
            if announced.isFired { announced = Signal() }
            return (buttonWhileWaiting, announced, !announcements.isEmpty)
        }
        if pending { return .announcement }
        let io = self.io
        let first = try await withThrowingTaskGroup(of: Trigger.self) { group in
            group.addTask { try await io.waitForWakeWord(); return .wakeWord }
            group.addTask { try await button.wait(); return .button }
            group.addTask { try await announcedSignal.wait(); return .announcement }
            defer { group.cancelAll() } // and the group waits for all three, so the microphone is free afterwards
            return try await group.next()!
        }
        try Task.checkCancellation()
        if first == .wakeWord { raise(.wakeWord) }
        return first
    }

    private func converse(_ trigger: Trigger) async throws {
        var text: String?
        var unavailable = false
        if trigger == .wakeWord {
            setState(.listening)
            do {
                text = try await listen(from: .phoneAfterWakeWord, startTimeout: settings.afterWakeWordStart)
                if let heard = text { text = WakePhrase.strip(heard) } // "hey Jarvis hey Jarvis": still waiting for the question
            } catch is SpeechUnavailable {
                unavailable = true
            }
        }

        defer { io.releaseCarAudio() }
        try await io.useCarAudio()

        if trigger == .announcement {
            try await speakAnnouncements()
            return
        }
        do {
            if unavailable { throw SpeechUnavailable(reason: "after the wake word") }
            if isBlank(text) {
                try await notice(SpokenLines.yes)
                setState(.listening)
                text = try await listenInCar(settings.listenStart)
            }
            guard var question = text, !isBlank(question) else {
                try await notice(SpokenLines.didNotCatch)
                return
            }
            if StopPhrase.matches(question) {
                try await notice(SpokenLines.okay)
                return
            }

            while true {
                let outcome = try await runTurn(question)
                try await speakAnnouncements()
                let window: Duration
                if outcome == .interrupted {
                    window = settings.listenStart
                } else if outcome == .answered && settings.followUpWindow > .zero {
                    window = settings.followUpWindow
                } else {
                    break
                }
                setState(.listening)
                guard let next = try await listenInCar(window), !isBlank(next) else { break }
                if StopPhrase.matches(next) {
                    // "Stop" / "never mind" after an answer or a barge-in: end the conversation, don't ask Litos.
                    try await notice(SpokenLines.okay)
                    break
                }
                question = next
            }
        } catch is SpeechUnavailable {
            try await sayListeningIsBroken()
        }
    }

    /// Listens on the car for a question. Hearing only the wake word ("hey Jarvis" while already listening) gets a
    /// "Yes?" from the phone and one more listen, instead of going to Litos as the question.
    private func listenInCar(_ window: Duration) async throws -> String? {
        var window = window
        var attempt = 0
        while true {
            guard let heard = try await listen(from: .car, startTimeout: window), !isBlank(heard) else { return nil }
            let question = WakePhrase.strip(heard)
            if !question.isEmpty { return question }
            if attempt > 0 { return nil }
            attempt += 1
            try await notice(SpokenLines.yes)
            setState(.listening)
            window = settings.listenStart
        }
    }

    /// `io.listen`, remembering whether speech recognition works, so a breakdown is announced once per breakdown.
    private func listen(from: ListenFrom, startTimeout: Duration) async throws -> String? {
        io.useSpeechHints(hints.current)
        do {
            let heard = try await io.listen(from: from, startTimeout: startTimeout)
            lock.withLock { speechBrokenSaid = false }
            return heard
        } catch let error as SpeechUnavailable {
            log("Speech recognition couldn't start (\(error.reason)).")
            throw error
        }
    }

    /// Speech recognition can't start (2026-12-17: the wake word worked, then "Yes?", "Sorry, I didn't catch that"
    /// and silence, every time). Said once; after that a short tone, so the phone never just goes quiet.
    private func sayListeningIsBroken() async throws {
        let first = lock.withLock {
            defer { speechBrokenSaid = true }
            return !speechBrokenSaid
        }
        if first {
            try await notice(SpokenLines.speechUnavailable)
        } else {
            raise(.notice, "Speech recognition still isn't working.")
            io.playTone(.unavailable)
            try await Task.sleep(for: .milliseconds(600)) // let the tone play before the car audio is released
        }
    }

    private func runTurn(_ text: String) async throws -> TurnOutcome {
        let turnId = newId()
        let inbox = openInbox(turnId)
        defer {
            lock.withLock { turnTask = nil }
            closeInbox(turnId)
        }
        raise(.you, text)
        let task = Task<TurnOutcome, Error> { try await self.turnBody(text, turnId: turnId, inbox: inbox) }
        lock.withLock { turnTask = task }

        // Barge-in (§5.4): the wake word during the turn cuts Litos off, as the Talk button does.
        let bargedIn = Signal()
        let barge = Task { [io, log] in
            do {
                try await io.waitForBargeIn()
                log("Wake word while Litos was talking: interrupting.")
                bargedIn.fire()
                task.cancel()
            } catch {}
        }

        let result: Result<TurnOutcome, Error>
        do {
            result = .success(try await withTaskCancellationHandler {
                try await task.value
            } onCancel: {
                task.cancel()
            })
        } catch {
            result = .failure(error)
        }
        // Give the microphone back before anything listens again.
        barge.cancel()
        await barge.value

        switch result {
        case .success(let outcome):
            return outcome
        case .failure(let error):
            let stopping = lock.withLock { driveStopping }
            if task.isCancelled && !Task.isCancelled {
                if bargedIn.isFired {
                    // The driver is already saying the next thing: listen at once, tell the PC on the side.
                    raise(.notice, SpokenLines.interrupted)
                    sendCancelInBackground(turnId)
                    return .interrupted
                }
                // The button: stop talking, tell the PC to stop too, then listen.
                raise(.notice, "Stopped.")
                await sendCancelOutsideThisTask(turnId)
                return .interrupted
            }
            if Task.isCancelled && !stopping {
                // A phone call: the PC needn't keep working on an answer nobody will hear.
                await sendCancelOutsideThisTask(turnId)
            }
            throw error
        }
    }

    private func turnBody(_ text: String, turnId: String, inbox: Inbox<VoiceReply>) async throws -> TurnOutcome {
        setState(.sending)
        let request = VoiceRequest.turn(deviceId: deviceId, sessionId: sessionId, turnId: turnId, text: text)
        guard try await sendWithRetry(request) else { return .failed }
        let sent = clock.now
        // The phone's own lines follow the language of the question (2026-12-17: an English question after a Hindi
        // answer got "अभी देखता हूँ।").
        let hindiQuestion = Hinglish.looksHindi(text)
        lock.withLock { hindi = hindiQuestion }

        // docs/ReadMe_VoiceDriveConversation.md §5.1: something audible within about 1.5 s, and no long silences.
        var acked = false
        var warnedNoAck = false
        var fillerDue: ContinuousClock.Instant? = settings.fillerAfter > .zero ? sent + settings.fillerAfter : nil
        var lastSound = sent
        var quietGaps = 0
        var lastSeq = -1

        while true {
            var deadline = fillerDue ?? sent + settings.giveUpAfter
            if acked {
                deadline = min(deadline, lastSound + settings.stillWorkingEvery, sent + settings.giveUpAfter)
            } else {
                deadline = min(deadline, sent + (warnedNoAck ? settings.ackHard : settings.ackSoft))
            }
            let reply = try await inbox.next(timeout: max(.zero, deadline - clock.now))

            if let current = reply {
                if !acked {
                    acked = true
                    io.playTone(.thinking)
                    setState(.working)
                }
                lastSound = clock.now
                guard current.seq > lastSeq else {
                    log("Ignored repeated reply \(current.type) seq \(current.seq) for \(turnId).")
                    continue
                }
                lastSeq = current.seq
                switch current.type {
                case VoiceReplyTypes.tool where !isBlank(current.text):
                    fillerDue = nil
                    hints.add(from: current.text!)
                    raise(.tool, current.text)
                    try await speak(current.text!)
                    setState(.working)
                case VoiceReplyTypes.say where !isBlank(current.text):
                    fillerDue = nil
                    hints.add(from: current.text!)
                    raise(.litos, current.text)
                    try await speak(current.text!)
                    setState(.working)
                case VoiceReplyTypes.error:
                    try await notice(current.text ?? "Sorry, something went wrong on the computer.")
                    return .answered
                case VoiceReplyTypes.done:
                    return .answered
                default:
                    break
                }
                lastSound = clock.now
                quietGaps = 0
                continue
            }

            let now = clock.now
            if let due = fillerDue, now >= due {
                fillerDue = nil
                try await notice(nextLine(SpokenLines.fillers, SpokenLines.hindiFillers))
                setState(acked ? .working : .sending)
                lastSound = clock.now
                continue
            }
            if !acked {
                if now - sent >= settings.ackHard {
                    try await notice(SpokenLines.notAnswering)
                    return .failed
                }
                if !warnedNoAck && now - sent >= settings.ackSoft {
                    warnedNoAck = true
                    try await notice(SpokenLines.stillTrying)
                }
                continue
            }
            if now - sent >= settings.giveUpAfter {
                try await notice(SpokenLines.takingAWhile)
                return .failed
            }
            if now - lastSound >= settings.stillWorkingEvery {
                quietGaps += 1
                if quietGaps % 2 == 0 {
                    try await notice(nextLine(SpokenLines.stillOnIt, SpokenLines.hindiStillOnIt))
                    setState(.working)
                } else {
                    io.playTone(.stillWorking)
                }
                lastSound = clock.now
            }
        }
    }

    /// The next of the phone's own lines, taking turns; Hindi ones if the conversation is in Hindi.
    private func nextLine(_ english: [String], _ hindiLines: [String]) -> String {
        lock.withLock {
            let lines = hindi ? hindiLines : english
            defer { lineTurn += 1 }
            return lines[lineTurn % lines.count]
        }
    }

    /// Retries with the same turn id, which the FIFO queue deduplicates, so a retry never runs a turn twice.
    private func sendWithRetry(_ request: VoiceRequest) async throws -> Bool {
        let started = clock.now
        var warned = false
        while true {
            do {
                guard try await withTimeout(settings.sendAttempt, { try await self.queue.send(request) }) != nil else {
                    throw TimeoutError()
                }
                return true
            } catch {
                if Task.isCancelled { throw CancellationError() }
                log(String(format: "Send failed after %.1f s: ", (clock.now - started).seconds) + describe(error))
                if !warned {
                    warned = true
                    try await notice(SpokenLines.signalTrouble)
                }
                if clock.now - started >= settings.sendGiveUp {
                    try await notice(SpokenLines.couldNotSend)
                    return false
                }
                try await Task.sleep(for: settings.sendRetryDelay)
            }
        }
    }

    /// Sends the cancel without waiting for it, so listening for the driver's next words starts at once.
    private func sendCancelInBackground(_ turnId: String) {
        Task { await self.sendCancelOutsideThisTask(turnId) }
    }

    /// Sends the cancel from a task of its own, so it goes out even though the caller's task was just cancelled.
    private func sendCancelOutsideThisTask(_ turnId: String) async {
        let request = VoiceRequest.cancel(deviceId: deviceId, sessionId: sessionId, turnId: turnId)
        await Task {
            do {
                guard try await withTimeout(self.settings.sendAttempt, { try await self.queue.send(request) }) != nil else {
                    throw TimeoutError()
                }
            } catch {
                self.log("Cancel didn't reach the PC: \(describe(error))")
            }
        }.value
    }

    /// Takes replies off the queue for the whole drive and hands each to the turn (or ping) waiting for it.
    private func poll() async {
        while !Task.isCancelled {
            do {
                for reply in try await queue.receive() {
                    if reply.type == VoiceReplyTypes.file {
                        if let file = reply.file { offerFile(file) }
                        continue
                    }
                    if reply.type == VoiceReplyTypes.notice {
                        // A background job finished: said at the next quiet moment, never over an answer.
                        if let text = reply.text, !isBlank(text) {
                            log("Notice from Litos: \(text)")
                            announce(text)
                        }
                        continue
                    }
                    if let inbox = lock.withLock({ inboxes[reply.turnId] }) {
                        inbox.post(reply)
                    } else {
                        log("Dropped \(reply.type) for \(reply.turnId): no longer waiting for that turn.")
                    }
                }
            } catch {
                if Task.isCancelled { return }
                log("Receiving replies failed: \(describe(error))")
                try? await Task.sleep(for: settings.pollRetryDelay)
            }
        }
    }

    private func offerFile(_ file: VoiceFile) {
        log("File from Litos: \(file.name) (\(file.size) bytes).")
        onFile?(file)
    }

    /// Speaks every pending announcement. One cut off (a call, the drive stopping) is lost, not repeated.
    private func speakAnnouncements() async throws {
        while let text = lock.withLock({ announcements.isEmpty ? nil : announcements.removeFirst() }) {
            raise(.notice, text)
            try await speak(text)
        }
    }

    private func speak(_ text: String) async throws {
        setState(.speaking)
        try await io.speak(text)
    }

    private func notice(_ text: String) async throws {
        raise(.notice, text)
        try await speak(text)
    }

    private func openInbox(_ turnId: String) -> Inbox<VoiceReply> {
        let inbox = Inbox<VoiceReply>()
        lock.withLock { inboxes[turnId] = inbox }
        return inbox
    }

    private func closeInbox(_ turnId: String) {
        lock.withLock { _ = inboxes.removeValue(forKey: turnId) }
    }

    private func remaining(_ limit: Duration, since: ContinuousClock.Instant) -> Duration {
        limit - (clock.now - since)
    }

    private func setState(_ newState: DriveState) {
        let changed: Bool = lock.withLock {
            if state == newState { return false }
            state = newState
            return true
        }
        if changed { raise(.state, state: newState) }
    }

    private func raise(_ kind: DriveEventKind, _ text: String? = nil, state: DriveState? = nil, latency: Duration? = nil) {
        onEvent?(DriveEvent(kind: kind, text: text, state: state, latency: latency))
    }
}

func isBlank(_ text: String?) -> Bool {
    text?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true
}

func describe(_ error: Error) -> String {
    if let local = error as? LocalizedError, let description = local.errorDescription { return "\(type(of: error)): \(description)" }
    return "\(type(of: error)): \(error.localizedDescription)"
}
