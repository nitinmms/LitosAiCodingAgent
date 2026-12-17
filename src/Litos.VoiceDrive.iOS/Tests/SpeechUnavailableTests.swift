import XCTest
@testable import LitosVoiceDrive

/// 2026-12-17: the wake word worked, then "Yes?", "Sorry, I didn't catch that" and silence, every time, because speech
/// recognition couldn't start. The driver is now told once, and after that hears a tone.
final class SpeechUnavailableTests: XCTestCase {
    typealias Drive = DriveSessionTests.Drive
    static let broken = FakeVoiceIo.broken

    func testCantListenAfterTheWakeWord_SaysSo_InsteadOfYesAndDidNotCatch() async throws {
        let drive = Drive().start()
        drive.io.willHear(Self.broken)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.speechUnavailable])
        XCTAssertTrue(drive.queue.turns.isEmpty)
        XCTAssertTrue(drive.events.contains { $0.kind == .notice && $0.text == SpokenLines.speechUnavailable })
        await drive.dispose()
    }

    func testSecondTime_JustATone() async throws {
        let drive = Drive().start()
        drive.io.willHear(Self.broken, Self.broken)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()
        drive.io.sayWakeWord()
        try await drive.backToWaiting(wakeWaits: 3)

        XCTAssertEqual(drive.io.spoken, [SpokenLines.speechUnavailable])
        XCTAssertEqual(drive.io.script.filter { $0 == "tone Unavailable" }.count, 1)
        await drive.dispose()
    }

    func testOnceItWorksAgain_ANewBreakdownIsAnnouncedAgain() async throws {
        let drive = Drive().start()
        drive.queue.respond = DriveSessionTests.answer((VoiceReplyTypes.say, "Fine."), (VoiceReplyTypes.done, nil))
        drive.io.willHear(Self.broken, "it works now", nil, Self.broken)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()
        drive.io.sayWakeWord()
        try await drive.backToWaiting(wakeWaits: 3)
        drive.io.sayWakeWord()
        try await drive.backToWaiting(wakeWaits: 4)

        XCTAssertEqual(drive.io.spoken, [SpokenLines.speechUnavailable, "Fine.", SpokenLines.speechUnavailable])
        await drive.dispose()
    }

    func testFollowUpCantListen_SaysSoAfterTheAnswer() async throws {
        let drive = Drive().start()
        drive.queue.respond = DriveSessionTests.answer((VoiceReplyTypes.say, "Sunny."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("weather", Self.broken)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, ["Sunny.", SpokenLines.speechUnavailable])
        await drive.dispose()
    }

    func testYesAndDidNotCatch_AreNowShownAndLogged() async throws {
        let drive = Drive().start()
        drive.io.willHear(nil, nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        XCTAssertEqual(drive.io.spoken, [SpokenLines.yes, SpokenLines.didNotCatch])
        XCTAssertTrue(drive.events.contains { $0.kind == .notice && $0.text == SpokenLines.yes })
        XCTAssertTrue(drive.events.contains { $0.kind == .notice && $0.text == SpokenLines.didNotCatch })
        await drive.dispose()
    }
}
