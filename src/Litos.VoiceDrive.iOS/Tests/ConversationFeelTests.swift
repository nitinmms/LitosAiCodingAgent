import XCTest
@testable import LitosVoiceDrive

/// docs/ReadMe_VoiceDriveConversation.md §5: the phone's own filler, no long silences, `notice` replies, and the
/// shorter pause after a finished sentence.
final class ConversationFeelTests: XCTestCase {
    typealias Drive = DriveSessionTests.Drive

    /// Filler after 60 ms; quiet-gap lines far away unless a test wants them.
    static var settings: DriveSettings {
        var settings = DriveSessionTests.fast
        settings.fillerAfter = .milliseconds(60)
        settings.stillWorkingEvery = .seconds(10)
        settings.giveUpAfter = .seconds(20)
        return settings
    }

    /// Acks at once, then answers after `delay`.
    static func slowAnswer(after delay: Duration, _ text: String) -> (VoiceRequest, FakePhoneQueue) async -> Void {
        { request, queue in
            queue.reply(request.turnId, VoiceReplyTypes.ack, 0)
            guard request.type == VoiceRequestTypes.turn else { return }
            try? await Task.sleep(for: delay)
            queue.reply(request.turnId, VoiceReplyTypes.say, 1, text)
            queue.reply(request.turnId, VoiceReplyTypes.done, 2)
        }
    }

    func testSlowAnswer_PhoneSaysOneFiller_ThenTheAnswer() async throws {
        let drive = Drive(Self.settings).start()
        drive.queue.respond = Self.slowAnswer(after: .milliseconds(250), "It's sunny.")
        drive.io.willHear("what's the weather", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.fillers[0], "It's sunny."])
        let script = drive.io.script
        XCTAssertLessThan(script.firstIndex(of: "tone Thinking")!, script.firstIndex(of: "say: " + SpokenLines.fillers[0])!)
        XCTAssertTrue(drive.events.contains { $0.kind == .notice && $0.text == SpokenLines.fillers[0] })
        await drive.dispose()
    }

    func testQuickAnswer_NoFiller() async throws {
        let drive = Drive(Self.settings).start()
        drive.queue.respond = DriveSessionTests.answer((VoiceReplyTypes.say, "Yes."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("are you there", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, ["Yes."])
        await drive.dispose()
    }

    func testToolLineBeforeTheFillerIsDue_CountsAsTheFirstSound() async throws {
        let drive = Drive(Self.settings).start()
        drive.queue.respond = { request, queue in
            queue.reply(request.turnId, VoiceReplyTypes.ack, 0)
            guard request.type == VoiceRequestTypes.turn else { return }
            queue.reply(request.turnId, VoiceReplyTypes.tool, 1, "Let me look that up.")
            try? await Task.sleep(for: .milliseconds(200))
            queue.reply(request.turnId, VoiceReplyTypes.say, 2, "Found it.")
            queue.reply(request.turnId, VoiceReplyTypes.done, 3)
        }
        drive.io.willHear("search for it", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, ["Let me look that up.", "Found it."])
        await drive.dispose()
    }

    func testFillersTakeTurns() async throws {
        let drive = Drive(Self.settings).start()
        drive.queue.respond = Self.slowAnswer(after: .milliseconds(200), "Done.")
        drive.io.willHear("first", "second", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.fillers[0], "Done.", SpokenLines.fillers[1], "Done."])
        await drive.dispose()
    }

    func testHindiQuestion_GetsAHindiFiller() async throws {
        let drive = Drive(Self.settings).start()
        drive.queue.respond = Self.slowAnswer(after: .milliseconds(200), "आज धूप है।")
        drive.io.willHear("आज मौसम कैसा है", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.hindiFillers[0], "आज धूप है।"])
        await drive.dispose()
    }

    func testFillersFollowTheLanguageOfTheQuestion_NotOfTheLastAnswer() async throws {
        let drive = Drive(Self.settings).start()
        drive.queue.respond = Self.slowAnswer(after: .milliseconds(200), "आज धूप है।")
        drive.io.willHear("aur kal ka weather", "Give me a poem about rose", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        // Hinglish in Latin letters gets a Hindi filler; an English question after a Hindi answer gets an English one.
        XCTAssertEqual(drive.io.spoken, [SpokenLines.hindiFillers[0], "आज धूप है।", SpokenLines.fillers[1], "आज धूप है।"])
        await drive.dispose()
    }

    func testLongQuiet_ToneThenSpokenLine_TakingTurns() async throws {
        var settings = Self.settings
        settings.fillerAfter = .zero
        settings.stillWorkingEvery = .milliseconds(60)
        let drive = Drive(settings).start()
        drive.queue.respond = Self.slowAnswer(after: .milliseconds(290), "Finally.")
        drive.io.willHear("slow job", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        let script = drive.io.script
        let firstTone = try XCTUnwrap(script.firstIndex(of: "tone StillWorking"))
        let firstLine = try XCTUnwrap(script.firstIndex(of: "say: " + SpokenLines.stillOnIt[0]))
        XCTAssertLessThan(firstTone, firstLine)
        XCTAssertLessThan(firstLine, script.firstIndex(of: "say: Finally.")!)
        await drive.dispose()
    }

    func testRepliesFromThePc_KeepThePhoneQuiet() async throws {
        var settings = Self.settings
        settings.stillWorkingEvery = .milliseconds(100)
        let drive = Drive(settings).start()
        drive.queue.respond = { request, queue in
            queue.reply(request.turnId, VoiceReplyTypes.ack, 0)
            guard request.type == VoiceRequestTypes.turn else { return }
            for seq in 1...4 {
                queue.reply(request.turnId, VoiceReplyTypes.tool, seq, "Step \(seq).")
                try? await Task.sleep(for: .milliseconds(50))
            }
            queue.reply(request.turnId, VoiceReplyTypes.done, 5)
        }
        drive.io.willHear("make it", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, ["Step 1.", "Step 2.", "Step 3.", "Step 4."])
        XCTAssertFalse(drive.io.script.contains("tone StillWorking"))
        await drive.dispose()
    }

    func testNoticeWhileWaiting_IsSpokenOnTheCar() async throws {
        let drive = Drive(Self.settings).start()
        try await Wait.until("waiting") { drive.io.wakeWaits >= 1 && drive.session.currentState == .waiting }

        drive.queue.reply("notice-1", VoiceReplyTypes.notice, 0, "Your PDF is ready.")
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.script.filter { $0 != "wake" }, ["car on", "say: Your PDF is ready.", "car off"])
        XCTAssertTrue(drive.events.contains { $0.kind == .notice && $0.text == "Your PDF is ready." })
        await drive.dispose()
    }

    func testNoticeDuringAnAnswer_IsSpokenAfterIt() async throws {
        let drive = Drive(Self.settings).start()
        drive.io.speakTime = .milliseconds(60)
        drive.queue.respond = { request, queue in
            queue.reply(request.turnId, VoiceReplyTypes.ack, 0)
            guard request.type == VoiceRequestTypes.turn else { return }
            queue.reply(request.turnId, VoiceReplyTypes.say, 1, "First part.")
            queue.reply("notice-9", VoiceReplyTypes.notice, 0, "Your PDF is ready.")
            queue.reply(request.turnId, VoiceReplyTypes.say, 2, "Second part.")
            queue.reply(request.turnId, VoiceReplyTypes.done, 3)
        }
        drive.io.willHear("tell me", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, ["First part.", "Second part.", "Your PDF is ready."])
        await drive.dispose()
    }

    func testEndOfSpeech() {
        XCTAssertEqual(EndOfSpeech.pause(after: "what's the weather in Delhi"), EndOfSpeech.quick)
        XCTAssertEqual(EndOfSpeech.pause(after: "aaj mausam kaisa hai"), EndOfSpeech.quick)
        XCTAssertEqual(EndOfSpeech.pause(after: "what's the weather and"), EndOfSpeech.full)
        XCTAssertEqual(EndOfSpeech.pause(after: "send me the, um"), EndOfSpeech.longer)
        XCTAssertEqual(EndOfSpeech.pause(after: "Okay Ab Aaj"), EndOfSpeech.longer) // 2026-12-17: sent mid-thought
        XCTAssertEqual(EndOfSpeech.pause(after: "Accha"), EndOfSpeech.longer)
        XCTAssertEqual(EndOfSpeech.pause(after: "so what do you think, okay"), EndOfSpeech.longer)
        XCTAssertEqual(EndOfSpeech.pause(after: "Delhi ka mausam aur"), EndOfSpeech.full)
        XCTAssertEqual(EndOfSpeech.pause(after: "दिल्ली का मौसम और"), EndOfSpeech.full)
        XCTAssertEqual(EndOfSpeech.pause(after: "what is the"), EndOfSpeech.full)
        XCTAssertEqual(EndOfSpeech.pause(after: "weather"), EndOfSpeech.full) // one word: probably more coming
        XCTAssertEqual(EndOfSpeech.pause(after: ""), EndOfSpeech.full)
        XCTAssertEqual(EndOfSpeech.pause(after: "what's the weather in Delhi", quickEnabled: false), EndOfSpeech.full)
    }

    func testHinglishDetection() {
        for hindi in ["aur kal ka weather", "Is Mamle mein RBI ki Kya guidance Hai", "G Bataye", "आज मौसम कैसा है",
                      "Kya Aap mujhe ek Gulab Ke Phool ka SVG image Bana kar Bhej sakte hain"] {
            XCTAssertTrue(Hinglish.looksHindi(hindi), hindi)
        }
        for english in ["Give me a poem about rose", "Which flower do I like the most", "So what do you recommend",
                        "Okay so Noori likes to dig the ground when it's a sunny day", "Tell me a poem from kids"] {
            XCTAssertFalse(Hinglish.looksHindi(english), english)
        }
    }

    func testDevanagariDetection() {
        XCTAssertTrue(hasDevanagari("ठीक है, done"))
        XCTAssertFalse(hasDevanagari("theek hai"))
    }
}

private final class Counter: @unchecked Sendable {
    private let lock = NSLock()
    private var value = 0
    func next() -> Int { lock.withLock { defer { value += 1 }; return value } }
}
