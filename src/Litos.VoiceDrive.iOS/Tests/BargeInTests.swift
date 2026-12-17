import XCTest
@testable import LitosVoiceDrive

/// docs/ReadMe_VoiceDriveConversation.md §5.4: "Hey Jarvis" while Litos talks cuts it off; "stop" ends there.
final class BargeInTests: XCTestCase {
    typealias Drive = DriveSessionTests.Drive

    func testWakeWordWhileLitosTalks_CutsItOff_CancelsOnThePc_AndTakesTheNextQuestion() async throws {
        let drive = Drive().start()
        drive.io.speakTime = .milliseconds(400)
        drive.queue.respond = DriveSessionTests.answer((VoiceReplyTypes.say, "A very long answer."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("first question", "what about tomorrow", nil)

        drive.io.sayWakeWord()
        try await Wait.until("the answer starts") { drive.io.spoken.contains("A very long answer.") }
        drive.io.sayWakeWordWhileLitosTalks()
        try await drive.backToWaiting()

        let script = drive.io.script
        let answer = try XCTUnwrap(script.firstIndex(of: "say: A very long answer."))
        XCTAssertEqual(Array(script[(answer + 1)...(answer + 2)]).sorted(), ["barge-in", "speech cut off"])
        XCTAssertEqual(script[answer + 3], "listen Car: what about tomorrow") // no "Yes?": the driver is already talking
        let turns = drive.queue.turns
        XCTAssertEqual(turns.map(\.text), ["first question", "what about tomorrow"])
        try await Wait.until("cancel sent") { drive.queue.sent.contains { $0.type == VoiceRequestTypes.cancel } }
        XCTAssertEqual(drive.queue.sent.filter { $0.type == VoiceRequestTypes.cancel }.map(\.turnId), [turns[0].turnId])
        XCTAssertTrue(drive.events.contains { $0.kind == .notice && $0.text == SpokenLines.interrupted })
        await drive.dispose()
    }

    func testStopAfterBargeIn_EndsTheConversation_WithoutAskingLitos() async throws {
        let drive = Drive().start()
        drive.io.speakTime = .milliseconds(400)
        drive.queue.respond = DriveSessionTests.answer((VoiceReplyTypes.say, "A very long answer."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("first question", "stop")

        drive.io.sayWakeWord()
        try await Wait.until("the answer starts") { drive.io.spoken.contains("A very long answer.") }
        drive.io.sayWakeWordWhileLitosTalks()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["first question"])
        XCTAssertEqual(drive.io.spoken.last, SpokenLines.okay)
        XCTAssertFalse(drive.io.script.contains("listen Car: (silence)")) // straight back to waiting
        await drive.dispose()
    }

    func testStopAsAFollowUp_IsNotSentToLitos() async throws {
        let drive = Drive().start()
        drive.queue.respond = DriveSessionTests.answer((VoiceReplyTypes.say, "Sure."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("what's the time", "never mind")

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.queue.turns.map(\.text), ["what's the time"])
        XCTAssertEqual(drive.io.spoken, ["Sure.", SpokenLines.okay])
        await drive.dispose()
    }

    func testNoBargeIn_TheTurnRunsAsBefore() async throws {
        let drive = Drive().start()
        drive.queue.respond = DriveSessionTests.answer((VoiceReplyTypes.say, "Done."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("question", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertFalse(drive.io.script.contains("barge-in"))
        XCTAssertFalse(drive.queue.sent.contains { $0.type == VoiceRequestTypes.cancel })
        await drive.dispose()
    }

    func testStopPhrases() {
        for phrase in ["stop", "Stop.", "never mind", "Never mind!", "bas", "Ruko", "बस", "that's enough", "thank you"] {
            XCTAssertTrue(StopPhrase.matches(phrase), phrase)
        }
        for question in ["stop the music in the kitchen", "what's the bus timing", "cancel my 3 pm meeting", "basket"] {
            XCTAssertFalse(StopPhrase.matches(question), question)
        }
    }
}
