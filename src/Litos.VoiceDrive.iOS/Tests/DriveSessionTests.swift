import XCTest
@testable import LitosVoiceDrive

/// tests/Litos.VoiceDrive.Core.Tests/DriveSessionTests.cs, against the Swift port.
final class DriveSessionTests: XCTestCase {
    /// The §5 timing rules shrunk to milliseconds; the proportions are kept.
    static let fast = DriveSettings(
        afterWakeWordStart: .milliseconds(30),
        listenStart: .milliseconds(30),
        followUpWindow: .milliseconds(30),
        sendAttempt: .milliseconds(300),
        sendRetryDelay: .milliseconds(10),
        sendGiveUp: .milliseconds(200),
        ackSoft: .milliseconds(150),
        ackHard: .milliseconds(400),
        stillWorkingEvery: .milliseconds(80),
        giveUpAfter: .milliseconds(500),
        pingTimeout: .milliseconds(200),
        pollRetryDelay: .milliseconds(10))

    final class Drive: @unchecked Sendable {
        let queue = FakePhoneQueue()
        let io = FakeVoiceIo()
        let session: DriveSession
        private let lock = NSLock()
        private var _events: [DriveEvent] = []
        private var _files: [VoiceFile] = []
        private(set) var run: Task<Void, Never>?

        var events: [DriveEvent] { lock.withLock { _events } }
        var files: [VoiceFile] { lock.withLock { _files } }

        init(_ settings: DriveSettings = DriveSessionTests.fast) {
            var deliver: ((VoiceFile) -> Void)?
            session = DriveSession(queue: queue, io: io, settings: settings, deviceId: "phone-1", onFile: { deliver?($0) })
            deliver = { [lock] file in lock.withLock { self._files.append(file) } }
            session.onEvent = { [lock] event in lock.withLock { self._events.append(event) } }
        }

        @discardableResult
        func start() -> Drive {
            let session = self.session
            run = Task { await session.run() }
            return self
        }

        /// Waits until a whole exchange is over: car audio released and waiting for the wake word again.
        func backToWaiting(wakeWaits: Int = 2, file: StaticString = #filePath, line: UInt = #line) async throws {
            try await Wait.until("back to waiting", file: file, line: line) {
                io.wakeWaits >= wakeWaits && session.currentState == .waiting && !io.carOn
            }
        }

        func stop() { run?.cancel() }

        func dispose() async {
            run?.cancel()
            await run?.value
        }
    }

    static func answer(_ replies: (String, String?)...) -> (VoiceRequest, FakePhoneQueue) async -> Void {
        { request, queue in
            queue.reply(request.turnId, VoiceReplyTypes.ack, 0)
            guard request.type == VoiceRequestTypes.turn else { return }
            for (seq, reply) in replies.enumerated() { queue.reply(request.turnId, reply.0, seq + 1, reply.1) }
        }
    }

    func testQuestionInOneBreathWithTheWakeWord_IsSent_AndTheAnswerIsSpokenOnTheCar() async throws {
        let drive = Drive().start()
        drive.queue.respond = Self.answer((VoiceReplyTypes.say, "March came to two thousand six hundred."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("what was the March total", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["what was the March total"])
        XCTAssertEqual(drive.io.script, [
            "wake",
            "listen PhoneAfterWakeWord: what was the March total",
            "car on",
            "tone Thinking",
            "say: March came to two thousand six hundred.",
            "listen Car: (silence)",
            "car off",
        ])
        let turn = try XCTUnwrap(drive.queue.turns.first)
        XCTAssertEqual(turn.sessionId, drive.session.sessionId)
        XCTAssertEqual(turn.deviceId, "phone-1")
        await drive.dispose()
    }

    func testWakeWordAlone_AsksYes_ThenListensOnTheCar() async throws {
        let drive = Drive().start()
        drive.io.willHear(nil, "what time is it", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["what time is it"])
        let script = drive.io.script
        XCTAssertLessThan(script.firstIndex(of: "say: Yes?")!, script.firstIndex(of: "listen Car: what time is it")!)
        XCTAssertLessThan(script.firstIndex(of: "car on")!, script.firstIndex(of: "say: Yes?")!)
        await drive.dispose()
    }

    func testWakeWordSaidAgainAsAFollowUp_GetsYes_AndIsNotSentToLitos() async throws {
        let drive = Drive().start()
        drive.queue.respond = Self.answer((VoiceReplyTypes.say, "Sure."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("first question", "hey Jarvis", "give me some tips on running the 400 m", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["first question", "give me some tips on running the 400 m"])
        let script = drive.io.script
        XCTAssertLessThan(script.firstIndex(of: "listen Car: hey Jarvis")!, script.firstIndex(of: "say: Yes?")!)
        XCTAssertLessThan(script.firstIndex(of: "say: Yes?")!, script.firstIndex(of: "listen Car: give me some tips on running the 400 m")!)
        await drive.dispose()
    }

    func testWakeWordTwiceInARow_StopsAfterTheSecondYes() async throws {
        let drive = Drive().start()
        drive.queue.respond = Self.answer((VoiceReplyTypes.say, "Sure."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("first question", "hey Jarvis", "Hey Jarvis.")

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["first question"])
        XCTAssertEqual(drive.io.spoken, ["Sure.", SpokenLines.yes])
        await drive.dispose()
    }

    func testWakePhraseRepeatedWithTheQuestion_IsLeftOut() async throws {
        let drive = Drive().start()
        drive.io.willHear("hey Jarvis what time is it", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["what time is it"])
        await drive.dispose()
    }

    func testOnlyTheWakePhraseAfterTheWakeWord_AsksYes() async throws {
        let drive = Drive().start()
        drive.io.willHear("hey Jarvis", "what time is it", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["what time is it"])
        XCTAssertTrue(drive.io.script.contains("say: Yes?"))
        await drive.dispose()
    }

    func testWakePhrase_IsDroppedOnlyFromTheStart() {
        let cases: [(String, String)] = [
            ("hey Jarvis", ""),
            ("Hey Jarvis.", ""),
            ("hey jarvis, what's the weather", "what's the weather"),
            ("OK Jarvis play the news", "play the news"),
            ("a Jarvis kya haal hai", "kya haal hai"),
            ("hey javis", ""),
            ("Jarvis", ""),
            ("what does Jarvis mean in Iron Man", "what does Jarvis mean in Iron Man"), // only at the start
            ("hey can you help me", "hey can you help me"),
            ("Jarvisburg in North Carolina", "Jarvisburg in North Carolina"),
        ]
        for (heard, question) in cases { XCTAssertEqual(WakePhrase.strip(heard), question, heard) }
    }

    func testNothingSaidAfterYes_SaysDidNotCatch_AndSendsNothing() async throws {
        let drive = Drive().start()
        drive.io.willHear(nil, nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.yes, SpokenLines.didNotCatch])
        XCTAssertTrue(drive.queue.turns.isEmpty)
        await drive.dispose()
    }

    func testFollowUp_NeedsNoWakeWord_AndStaysInTheSameSession() async throws {
        let drive = Drive().start()
        drive.queue.respond = Self.answer((VoiceReplyTypes.say, "Sure."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("first question", "and a follow-up", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        let turns = drive.queue.turns
        XCTAssertEqual(turns.map(\.text), ["first question", "and a follow-up"])
        XCTAssertEqual(Set(turns.map(\.sessionId)).count, 1)
        XCTAssertNotEqual(turns[0].turnId, turns[1].turnId)
        XCTAssertEqual(drive.io.script.filter { $0 == "wake" }.count, 1)
        XCTAssertEqual(drive.io.script.filter { $0 == "car on" }.count, 1)
        await drive.dispose()
    }

    func testFollowUpsTurnedOff_GoStraightBackToWaiting() async throws {
        var settings = Self.fast
        settings.followUpWindow = .zero
        let drive = Drive(settings).start()
        drive.io.willHear("one question")

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertFalse(drive.io.script.contains { $0.hasPrefix("listen Car") })
        await drive.dispose()
    }

    func testLateAck_SaysStillTrying_ThenCarriesOn() async throws {
        let drive = Drive().start()
        let answer = Self.answer((VoiceReplyTypes.say, "Done it."), (VoiceReplyTypes.done, nil))
        drive.queue.respond = { request, queue in
            if request.type == VoiceRequestTypes.turn { try? await Task.sleep(for: .milliseconds(250)) } // between soft (150) and hard (400)
            await answer(request, queue)
        }
        drive.io.willHear("do the thing", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.stillTrying, "Done it."])
        await drive.dispose()
    }

    func testNoAck_SaysNotAnswering_AndDoesNotListenForFollowUps() async throws {
        let drive = Drive().start()
        drive.queue.respond = { request, queue in
            if request.type == VoiceRequestTypes.ping { queue.reply(request.turnId, VoiceReplyTypes.ack, 0) }
        }
        drive.io.willHear("anyone home")

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.stillTrying, SpokenLines.notAnswering])
        XCTAssertFalse(drive.io.script.contains { $0.hasPrefix("listen Car") })
        XCTAssertTrue(drive.events.contains { $0.kind == .notice && $0.text == SpokenLines.notAnswering })
        await drive.dispose()
    }

    func testSendFails_WarnsOnce_AndRetriesWithTheSameTurnId() async throws {
        let drive = Drive()
        drive.queue.failingAttempts = [2, 3] // attempt 1 is the drive's opening ping
        drive.start()
        try await Wait.until("the ping went out") { drive.queue.attempts >= 1 }
        drive.queue.respond = Self.answer((VoiceReplyTypes.say, "Got it."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("send this", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.signalTrouble, "Got it."])
        let turnAttempts = drive.queue.attempted.filter { $0.type == VoiceRequestTypes.turn }
        XCTAssertEqual(turnAttempts.count, 3)
        XCTAssertEqual(Set(turnAttempts.map(\.deduplicationId)).count, 1)
        XCTAssertEqual(drive.queue.turns.count, 1)
        await drive.dispose()
    }

    func testSendNeverSucceeds_GivesUpAndSaysSo() async throws {
        let drive = Drive()
        drive.queue.failingAttempts = Set(2...501)
        drive.start()
        try await Wait.until("the ping went out") { drive.queue.attempts >= 1 }
        drive.io.willHear("send this")

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.signalTrouble, SpokenLines.couldNotSend])
        XCTAssertTrue(drive.queue.turns.isEmpty)
        await drive.dispose()
    }

    func testRepliesForOtherTurns_AndRepeatedReplies_AreNotSpoken() async throws {
        let drive = Drive().start()
        drive.queue.respond = { request, queue in
            queue.reply(request.turnId, VoiceReplyTypes.ack, 0)
            guard request.type == VoiceRequestTypes.turn else { return }
            queue.reply("an-old-turn", VoiceReplyTypes.say, 5, "Stale answer.")
            queue.reply(request.turnId, VoiceReplyTypes.say, 1, "Fresh answer.")
            queue.reply(request.turnId, VoiceReplyTypes.say, 1, "Fresh answer.")
            queue.reply(request.turnId, VoiceReplyTypes.done, 2)
        }
        drive.io.willHear("question", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, ["Fresh answer."])
        await drive.dispose()
    }

    func testToolLines_AreSpokenInOrderWithTheAnswer() async throws {
        let drive = Drive().start()
        drive.queue.respond = Self.answer((VoiceReplyTypes.tool, "Let me work that out."), (VoiceReplyTypes.say, "About a thousand."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("average for South", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, ["Let me work that out.", "About a thousand."])
        XCTAssertTrue(drive.events.contains { $0.kind == .tool && $0.text == "Let me work that out." })
        XCTAssertTrue(drive.events.contains { $0.kind == .litos && $0.text == "About a thousand." })
        await drive.dispose()
    }

    func testQuietPc_PlaysTheStillWorkingTone() async throws {
        let drive = Drive().start()
        drive.queue.respond = { request, queue in
            queue.reply(request.turnId, VoiceReplyTypes.ack, 0)
            guard request.type == VoiceRequestTypes.turn else { return }
            try? await Task.sleep(for: .milliseconds(220)) // stillWorkingEvery is 80
            queue.reply(request.turnId, VoiceReplyTypes.say, 1, "Finally.")
            queue.reply(request.turnId, VoiceReplyTypes.done, 2)
        }
        drive.io.willHear("slow job", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        let script = drive.io.script
        let tone = try XCTUnwrap(script.firstIndex(of: "tone StillWorking"))
        XCTAssertLessThan(tone, script.firstIndex(of: "say: Finally.")!)
        await drive.dispose()
    }

    func testVeryLongTurn_StopsWaitingAfterTheLimit() async throws {
        let drive = Drive().start()
        drive.queue.respond = Self.answer() // ack, then nothing
        drive.io.willHear("huge job")

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        // Quiet gaps along the way: a tone, then a spoken "still on it", taking turns (ReadMe_VoiceDriveConversation §5.1).
        XCTAssertEqual(drive.io.spoken.last, SpokenLines.takingAWhile)
        XCTAssertTrue(drive.io.spoken.dropLast().allSatisfy { SpokenLines.stillOnIt.contains($0) })
        XCTAssertFalse(drive.io.spoken.dropLast().isEmpty)
        XCTAssertFalse(drive.io.script.contains { $0.hasPrefix("listen Car") })
        await drive.dispose()
    }

    func testErrorReply_IsSpoken_AndFollowUpsStillWork() async throws {
        let drive = Drive().start()
        drive.queue.respond = Self.answer((VoiceReplyTypes.error, "Sorry, something went wrong on the computer."))
        drive.io.willHear("break it", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, ["Sorry, something went wrong on the computer."])
        XCTAssertTrue(drive.io.script.contains("listen Car: (silence)"))
        await drive.dispose()
    }

    func testButtonWhileSpeaking_CutsOff_CancelsOnThePc_AndListens() async throws {
        let drive = Drive().start()
        drive.io.speakTime = .milliseconds(400)
        drive.queue.respond = Self.answer((VoiceReplyTypes.say, "A very long answer."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("first question", "something else", nil)

        drive.io.sayWakeWord()
        try await Wait.until("the answer starts") { drive.io.spoken.contains("A very long answer.") }
        drive.session.press()
        try await drive.backToWaiting()

        let script = drive.io.script
        XCTAssertEqual(script[script.firstIndex(of: "say: A very long answer.")! + 1], "speech cut off")
        let turns = drive.queue.turns
        XCTAssertEqual(turns.map(\.text), ["first question", "something else"])
        let cancels = drive.queue.sent.filter { $0.type == VoiceRequestTypes.cancel }
        XCTAssertEqual(cancels.map(\.turnId), [turns[0].turnId])
        XCTAssertTrue(script.contains("listen Car: something else"))
        await drive.dispose()
    }

    func testCallWhileSpeaking_CutsOff_CancelsOnThePc_ReleasesTheCar_AndListensForNothingUntilItEnds() async throws {
        let drive = Drive().start()
        drive.io.speakTime = .milliseconds(400)
        drive.queue.respond = Self.answer((VoiceReplyTypes.say, "A very long answer."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("first question")

        drive.io.sayWakeWord()
        try await Wait.until("the answer starts") { drive.io.spoken.contains("A very long answer.") }
        drive.session.callStarted()
        try await Wait.until("paused") { drive.events.contains { $0.kind == .notice && $0.text == SpokenLines.pausedForCall } }

        XCTAssertTrue(drive.session.isOnCall)
        XCTAssertFalse(drive.io.carOn)
        let script = drive.io.script
        XCTAssertEqual(script[script.firstIndex(of: "say: A very long answer.")! + 1], "speech cut off")
        XCTAssertEqual(script.last, "car off")
        let cancels = drive.queue.sent.filter { $0.type == VoiceRequestTypes.cancel }
        XCTAssertEqual(cancels.map(\.turnId), drive.queue.turns.map(\.turnId))
        XCTAssertFalse(drive.io.spoken.contains(SpokenLines.pausedForCall)) // shown and logged, never spoken

        try await Task.sleep(for: .milliseconds(150)) // a whole follow-up window and more: still nothing listening
        XCTAssertEqual(drive.io.wakeWaits, 1)
        XCTAssertEqual(drive.io.script.count, script.count)

        drive.session.callEnded()
        try await Wait.until("waiting for the wake word again") { drive.io.wakeWaits >= 2 }
        XCTAssertFalse(drive.session.isOnCall)
        await drive.dispose()
    }

    func testCallWhileWaiting_StopsTheWakeWord_IgnoresTheButton_AndCarriesOnAfterwards() async throws {
        let drive = Drive().start()
        try await Wait.until("waiting") { drive.io.wakeWaits >= 1 && drive.session.currentState == .waiting }

        drive.session.callStarted()
        drive.session.callStarted() // ringing, then answered: one call
        drive.session.press()
        try await Task.sleep(for: .milliseconds(150))

        XCTAssertEqual(drive.io.wakeWaits, 1)
        XCTAssertTrue(drive.io.spoken.isEmpty)
        XCTAssertFalse(drive.io.carOn)

        drive.session.callEnded()
        drive.session.callEnded()
        try await Wait.until("waiting for the wake word again") { drive.io.wakeWaits >= 2 }
        try await Task.sleep(for: .milliseconds(50))
        XCTAssertTrue(drive.io.spoken.isEmpty) // the button pressed during the call doesn't fire afterwards

        drive.io.willHear("after the call", nil)
        drive.io.sayWakeWord()
        try await drive.backToWaiting(wakeWaits: 3)
        XCTAssertEqual(drive.queue.turns.map(\.text), ["after the call"])
        XCTAssertFalse(drive.queue.sent.contains { $0.type == VoiceRequestTypes.cancel })
        await drive.dispose()
    }

    func testCallEnded_WithoutACall_ChangesNothing() async throws {
        let drive = Drive().start()
        drive.io.willHear("hello", nil)
        try await Wait.until("waiting") { drive.io.wakeWaits >= 1 }

        drive.session.callEnded()
        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["hello"])
        XCTAssertFalse(drive.events.contains { $0.text == SpokenLines.pausedForCall })
        await drive.dispose()
    }

    static func file(_ name: String) -> VoiceFile {
        VoiceFile(fileId: "f-" + name, name: name, size: 100, contentType: "application/pdf", url: "https://example/x",
                  expiresAt: Date().addingTimeInterval(7 * 86400))
    }

    func testFileReply_IsHandedOver_EvenWithNoTurnWaitingForIt() async throws {
        let drive = Drive().start()
        try await Wait.until("waiting") { drive.session.currentState == .waiting }

        drive.queue.reply(.forFile(Self.file("strategy.pdf")))
        try await Wait.until("the file handed over") { !drive.files.isEmpty }

        XCTAssertEqual(drive.files.map(\.name), ["strategy.pdf"])
        XCTAssertTrue(drive.io.spoken.isEmpty) // the receiver announces once it's saved, not the session
        await drive.dispose()
    }

    func testFileReply_DuringAnAnswer_DoesNotDisturbTheTurn() async throws {
        let drive = Drive().start()
        drive.queue.respond = { request, queue in
            queue.reply(request.turnId, VoiceReplyTypes.ack, 0)
            guard request.type == VoiceRequestTypes.turn else { return }
            queue.reply(request.turnId, VoiceReplyTypes.say, 1, "I'll make the PDF now.")
            queue.reply(.forFile(Self.file("strategy.pdf")))
            queue.reply(request.turnId, VoiceReplyTypes.say, 2, "It's on its way.")
            queue.reply(request.turnId, VoiceReplyTypes.done, 3)
        }
        drive.io.willHear("make me a pdf", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, ["I'll make the PDF now.", "It's on its way."])
        XCTAssertEqual(drive.files.count, 1)
        await drive.dispose()
    }

    func testAnnouncementWhileWaiting_IsSpokenOnTheCar_ThenBackToWaiting() async throws {
        let drive = Drive().start()
        try await Wait.until("waiting") { drive.io.wakeWaits >= 1 && drive.session.currentState == .waiting }

        drive.session.announce("I've saved the PDF strategy to your phone.")
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.script.filter { $0 != "wake" }, ["car on", "say: I've saved the PDF strategy to your phone.", "car off"])
        XCTAssertTrue(drive.queue.turns.isEmpty)
        await drive.dispose()
    }

    func testAnnouncementDuringAnAnswer_WaitsForTheAnswerToFinish() async throws {
        let drive = Drive().start()
        drive.io.speakTime = .milliseconds(100)
        drive.queue.respond = Self.answer((VoiceReplyTypes.say, "Here is the answer."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("question", nil)

        drive.io.sayWakeWord()
        try await Wait.until("the answer starts") { drive.io.spoken.contains("Here is the answer.") }
        drive.session.announce("I've saved the file to your phone.")
        try await drive.backToWaiting()

        let script = drive.io.script
        let answer = script.firstIndex(of: "say: Here is the answer.")!
        XCTAssertEqual(script[answer + 1], "say: I've saved the file to your phone.")
        XCTAssertEqual(script[answer + 2], "listen Car: (silence)") // then the follow-up window as usual
        XCTAssertEqual(drive.io.spoken.filter { $0.contains("saved") }.count, 1)
        await drive.dispose()
    }

    func testAnnouncementDuringACall_WaitsUntilTheCallEnds() async throws {
        let drive = Drive().start()
        try await Wait.until("waiting") { drive.io.wakeWaits >= 1 }
        drive.session.callStarted()
        try await Task.sleep(for: .milliseconds(30))

        drive.session.announce("I've saved the file to your phone.")
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertTrue(drive.io.spoken.isEmpty)

        drive.session.callEnded()
        try await Wait.until("spoken after the call") { !drive.io.spoken.isEmpty }
        try await drive.backToWaiting()
        XCTAssertEqual(drive.io.spoken, ["I've saved the file to your phone."])
        await drive.dispose()
    }

    func testFileSavedLine() {
        XCTAssertEqual(SpokenLines.fileSaved("tic-tac-toe-strategy.pdf"), "I've saved the PDF tic tac toe strategy to your phone.")
        XCTAssertEqual(SpokenLines.fileSaved("march_sales.xlsx"), "I've saved the spreadsheet march sales to your phone.")
        XCTAssertEqual(SpokenLines.fileSaved("photo.jpg"), "I've saved the picture photo to your phone.")
        XCTAssertEqual(SpokenLines.fileSaved("archive.zip"), "I've saved the file archive to your phone.")
    }

    func testButtonWhileWaiting_StartsAConversation_WithYes() async throws {
        let drive = Drive().start()
        drive.io.willHear("what's next", nil)
        try await Wait.until("waiting") { drive.session.currentState == .waiting }

        drive.session.press()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["what's next"])
        XCTAssertFalse(drive.io.script.contains { $0.hasPrefix("listen PhoneAfterWakeWord") })
        XCTAssertEqual(drive.io.script.first { $0.hasPrefix("say:") }, "say: Yes?")
        await drive.dispose()
    }

    func testOpeningPing_ReportsThePcOnline() async throws {
        let drive = Drive().start()

        try await Wait.until("PC online") { drive.events.contains { $0.kind == .pcOnline } }

        XCTAssertNotNil(drive.events.first { $0.kind == .pcOnline }?.latency)
        XCTAssertEqual(drive.queue.sent.first?.type, VoiceRequestTypes.ping)
        await drive.dispose()
    }

    func testOpeningPing_WithNoAck_ReportsThePcOffline() async throws {
        let drive = Drive()
        drive.queue.respond = { _, _ in }
        drive.start()

        try await Wait.until("PC offline") { drive.events.contains { $0.kind == .pcOffline } }
        await drive.dispose()
    }

    func testWakeWordEngineFailure_DoesNotEndTheDrive() async throws {
        let drive = Drive()
        drive.io.wakeFailure = OrtError(message: "microphone busy")
        drive.start()
        drive.io.willHear("still there?", nil)

        try await Wait.until("waiting again after the failure") { drive.io.wakeWaits >= 2 }
        drive.io.sayWakeWord()
        try await drive.backToWaiting(wakeWaits: 3)

        XCTAssertEqual(drive.queue.turns.map(\.text), ["still there?"])
        await drive.dispose()
    }

    func testStoppingMidTurn_EndsTheDrive_AndReleasesTheCar() async throws {
        let drive = Drive().start()
        drive.queue.respond = Self.answer() // never finishes
        drive.io.willHear("long job")
        drive.io.sayWakeWord()
        try await Wait.until("working") { drive.session.currentState == .working }

        drive.stop()
        let finished = try await withTimeout(.seconds(5)) { await drive.run?.value }
        XCTAssertNotNil(finished, "the drive didn't stop")

        XCTAssertEqual(drive.session.currentState, .stopped)
        XCTAssertFalse(drive.io.carOn)
        XCTAssertFalse(drive.queue.sent.contains { $0.type == VoiceRequestTypes.cancel }) // stopping isn't a cancel
        await drive.dispose()
    }
}
