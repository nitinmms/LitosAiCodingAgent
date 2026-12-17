import XCTest
@testable import LitosVoiceDrive

/// 2026-12-17: "NIFT Raebareli" was heard as "nifty dry Bareilly". Names from Litos's answers now go to the recogniser.
final class SpeechHintsTests: XCTestCase {
    func testNamesFromAnAnswer() {
        let names = SpeechHints.names(in: "NIFT Raebareli is the National Institute of Fashion Technology campus in Raebareli, Uttar Pradesh.")
        for expected in ["NIFT Raebareli", "National Institute", "Fashion Technology", "Raebareli", "Uttar Pradesh"] {
            XCTAssertTrue(names.contains(expected), "\(expected) in \(names)")
        }
    }

    func testTitlesAndInitialsStayWithTheName() {
        let names = SpeechHints.names(in: "The current director is Prof. Dr. Jonalee D. Bajpai, who took over in July.")
        XCTAssertTrue(names.contains("Jonalee D Bajpai"), "\(names)")
        XCTAssertTrue(names.contains("July"))
        XCTAssertFalse(names.contains("The"))
        XCTAssertFalse(names.contains("Prof"))
    }

    func testCapitalisedSentenceStartsAreNotNames() {
        let names = SpeechHints.names(in: "Students rely on e-rickshaws. Older listings still show it. Yes, it does. Want the dates?")
        XCTAssertEqual(names, [])
    }

    func testNamesInsideSentences_AcronymsAndPossessives() {
        let names = SpeechHints.names(in: "Make it about Noori's walk. RBI raised the rate, said the BBC.")
        XCTAssertEqual(Set(names), ["Noori", "RBI", "BBC"])
    }

    func testDevanagariHasNoNames() {
        XCTAssertEqual(SpeechHints.names(in: "आपको गुलाब का फूल सबसे ज़्यादा पसंद है।"), [])
    }

    func testMostRecentFirst_NoDuplicates_AndLimited() {
        let hints = SpeechHints()
        hints.add(from: "It is near Lucknow and Kanpur.")
        hints.add(from: "Closer to Lucknow than Delhi.")
        XCTAssertEqual(hints.current, ["Lucknow", "Delhi", "Kanpur"])
        let letters = Array("abcdefghijklmnopqrstuvwxyz")
        for i in 0..<60 { hints.add(from: "Ask about Town\(letters[i / 26])\(letters[i % 26]) now.") }
        XCTAssertEqual(hints.current.count, SpeechHints.limit)
    }

    func testTheFollowUpListenGetsTheNamesFromTheAnswer() async throws {
        let drive = DriveSessionTests.Drive().start()
        drive.queue.respond = DriveSessionTests.answer(
            (VoiceReplyTypes.say, "NIFT Raebareli is in Uttar Pradesh."), (VoiceReplyTypes.done, nil))
        drive.io.willHear("tell me about nifty", nil)

        drive.io.sayWakeWord()
        try await drive.backToWaiting()

        let perListen = drive.io.hintsPerListen
        XCTAssertEqual(perListen.first, []) // nothing known yet for the first question
        XCTAssertTrue(perListen.last?.contains("NIFT Raebareli") == true, "\(perListen)")
        XCTAssertTrue(perListen.last?.contains("Uttar Pradesh") == true)
        await drive.dispose()
    }
}
