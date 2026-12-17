import Foundation

/// The phone's ears and mouth, as the conversation flow sees them (Litos.VoiceDrive.Core/Drive/VoiceIo.cs).
/// iOS implements it with AVAudioEngine + openWakeWord, the Speech framework, AVSpeechSynthesizer and the car's
/// Bluetooth hands-free route; the tests implement it with a script. Every async call honours task cancellation.
protocol VoiceIo: AnyObject {
    /// Listens silently (no beeps, mixing with other audio, so car music keeps playing) until the wake word is heard.
    func waitForWakeWord() async throws

    /// Recognises one utterance. Nil when nobody started speaking within `startTimeout` or nothing intelligible was said.
    func listen(from: ListenFrom, startTimeout: Duration) async throws -> String?

    /// Speaks one line and returns when it has been spoken. Cancelling stops it mid-word.
    func speak(_ text: String) async throws

    /// Switches speech in and out to the car's hands-free link (the car shows a "call"). A no-op if already on.
    func useCarAudio() async throws

    /// Ends the hands-free link so car music comes back. A no-op if it is off.
    func releaseCarAudio()

    func playTone(_ tone: DriveTone)
}

enum ListenFrom: String {
    /// Straight after the wake word, on the phone's microphone, to catch "…, what's the total" in one breath.
    case phoneAfterWakeWord = "PhoneAfterWakeWord"
    /// On the car's hands-free microphone, after "Yes?" or as a follow-up.
    case car = "Car"
}

enum DriveTone: String {
    /// The PC has the question (ack arrived).
    case thinking = "Thinking"
    /// The PC is still working and has said nothing for a while.
    case stillWorking = "StillWorking"
}

enum DriveState: String {
    case stopped, waiting, listening, sending, working, speaking
}

enum DriveEventKind {
    case state, wakeWord, you, litos, tool
    /// Something the phone itself said or noticed: "isn't answering", "stopped", signal trouble.
    case notice
    case pcOnline, pcOffline
}

struct DriveEvent {
    var at = Date()
    var kind: DriveEventKind
    var text: String?
    var state: DriveState?
    var latency: Duration?
}

/// Timing rules from docs/ReadMe_VoiceDrive.md §5, plus the conversation's listening windows.
struct DriveSettings {
    /// How long to wait for speech straight after the wake word before asking "Yes?".
    var afterWakeWordStart: Duration = .seconds(3)
    /// How long to wait for speech after "Yes?" or after an interruption.
    var listenStart: Duration = .seconds(6)
    /// Follow-ups without the wake word after an answer; zero turns follow-ups off.
    var followUpWindow: Duration = .seconds(8)
    /// One SendMessage attempt longer than this counts as a signal problem.
    var sendAttempt: Duration = .seconds(5)
    var sendRetryDelay: Duration = .seconds(2)
    /// Stop retrying a send after this long (the PC drops requests older than 60 s anyway).
    var sendGiveUp: Duration = .seconds(30)
    /// No ack this long after a successful send: "Still trying to reach your computer."
    var ackSoft: Duration = .seconds(10)
    /// No ack this long after a successful send: "Your computer at home isn't answering."
    var ackHard: Duration = .seconds(30)
    /// A "still working" tone after this long without anything to say, repeating.
    var stillWorkingEvery: Duration = .seconds(15)
    /// The phone stops waiting this long after sending; the PC keeps working.
    var giveUpAfter: Duration = .seconds(180)
    var pingTimeout: Duration = .seconds(10)
    var pollRetryDelay: Duration = .seconds(3)
}

/// Everything the phone says on its own behalf, in one place.
enum SpokenLines {
    static let yes = "Yes?"
    static let didNotCatch = "Sorry, I didn't catch that."
    static let signalTrouble = "I'm having trouble with the signal, I'll keep trying."
    static let couldNotSend = "I couldn't get that to your computer. The signal's too weak, try again in a bit."
    static let stillTrying = "Still trying to reach your computer."
    static let notAnswering = "Your computer at home isn't answering."
    static let takingAWhile = "This is taking a while. I'll keep going; ask me later."
    /// Shown and logged, never spoken: the call has the car's audio.
    static let pausedForCall = "Paused for a phone call."

    /// Said once a file Litos sent is saved on the phone: "I've saved the PDF tic tac toe strategy to your phone."
    static func fileSaved(_ fileName: String) -> String {
        let name = (fileName as NSString).lastPathComponent
        let title = (name as NSString).deletingPathExtension
            .replacingOccurrences(of: "_", with: " ").replacingOccurrences(of: "-", with: " ")
            .trimmingCharacters(in: .whitespaces)
        let kind: String
        switch (name as NSString).pathExtension.lowercased() {
        case "pdf": kind = "PDF"
        case "xlsx", "xls", "csv": kind = "spreadsheet"
        case "docx", "doc", "md", "txt": kind = "document"
        case "pptx", "ppt": kind = "presentation"
        case "png", "jpg", "jpeg", "gif", "webp", "heic": kind = "picture"
        default: kind = "file"
        }
        return title.isEmpty ? "I've saved a \(kind) to your phone." : "I've saved the \(kind) \(title) to your phone."
    }
}

/// The wake word said again where a question was expected (2026-12-16 car test: "hey Jarvis" went to Litos as the
/// question). A leading wake phrase is dropped from what was heard; if nothing is left, the drive asks "Yes?" itself.
enum WakePhrase {
    private static let leading = try! NSRegularExpression(
        pattern: #"^\W*(?:(?:hey|hi|hay|hai|ok|okay|a|hello)\W+)?(?:jarvis|jarvi|javis|jervis|jarvish|jarwis)\b\W*"#,
        options: [.caseInsensitive])

    /// What was heard without a leading wake phrase; empty if that was all.
    static func strip(_ heard: String) -> String {
        let range = NSRange(heard.startIndex..., in: heard)
        let stripped = leading.stringByReplacingMatches(in: heard, options: [], range: range, withTemplate: "")
        return stripped.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}
