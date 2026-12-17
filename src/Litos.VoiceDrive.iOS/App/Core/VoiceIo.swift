import Foundation

/// The phone's ears and mouth, as the conversation flow sees them (Litos.VoiceDrive.Core/Drive/VoiceIo.cs).
/// iOS implements it with AVAudioEngine + openWakeWord, the Speech framework, AVSpeechSynthesizer and the car's
/// Bluetooth hands-free route; the tests implement it with a script. Every async call honours task cancellation.
protocol VoiceIo: AnyObject {
    /// Listens silently (no beeps, mixing with other audio, so car music keeps playing) until the wake word is heard.
    func waitForWakeWord() async throws

    /// Recognises one utterance. Nil when nobody started speaking within `startTimeout` or nothing intelligible was said.
    /// Throws `SpeechUnavailable` when recognition couldn't start at all (after its own retry), so the drive can say
    /// so instead of "Sorry, I didn't catch that".
    func listen(from: ListenFrom, startTimeout: Duration) async throws -> String?

    /// Speaks one line and returns when it has been spoken. Cancelling stops it mid-word.
    func speak(_ text: String) async throws

    /// Switches speech in and out to the car's hands-free link (the car shows a "call"). A no-op if already on.
    func useCarAudio() async throws

    /// Ends the hands-free link so car music comes back. A no-op if it is off.
    func releaseCarAudio()

    func playTone(_ tone: DriveTone)

    /// Barge-in (docs/ReadMe_VoiceDriveConversation.md §5.4): listens for the wake word while a turn is running, Litos
    /// talking or working, and returns when the driver says it. Never returns (until cancelled) where that is off or
    /// impossible. Takes the microphone only while it runs.
    func waitForBargeIn() async throws

    /// Names the next listens should expect (recent names from Litos's answers), most recent first. iOS passes them to
    /// the recogniser as contextual strings, so "NIFT Raebareli" isn't heard as "nifty dry Bareilly".
    func useSpeechHints(_ hints: [String])
}

extension VoiceIo {
    func useSpeechHints(_ hints: [String]) {}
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
    /// Speech recognition couldn't start: the wake word was heard but the question can't be.
    case unavailable = "Unavailable"
}

/// Speech recognition couldn't start at all (2026-12-17: the Simulator's broken on-device model failed every listen in
/// under a second). Not "nobody spoke": the driver gets told rather than "Sorry, I didn't catch that".
struct SpeechUnavailable: Error {
    var reason: String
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
    /// Nothing to say this long after sending: the phone says a short filler itself ("One moment."), once per turn.
    /// Zero turns it off. (docs/ReadMe_VoiceDriveConversation.md §5.1)
    var fillerAfter: Duration = .milliseconds(1200)
    /// Once the PC has the question, no gap longer than this without a sound: a tone, and every second time a short
    /// spoken line ("Still on it.") instead. Any reply from the PC starts the gap again.
    var stillWorkingEvery: Duration = .seconds(8)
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
    /// Said once per drive when speech recognition can't start; after that a tone.
    static let speechUnavailable = "Sorry, I can't understand speech right now. Speech recognition isn't working on this phone."
    /// Said when the driver ends the conversation with "stop" or "never mind".
    static let okay = "Okay."
    /// Shown when the driver cut Litos off with the wake word.
    static let interrupted = "Interrupted."

    /// Said by the phone itself when the PC has nothing to say yet, taking turns. Hindi ones for a Hindi question.
    static let fillers = ["One moment.", "Let me check.", "Sure, give me a second."]
    static let hindiFillers = ["एक सेकंड।", "अभी देखता हूँ।", "हाँ, एक मिनट।"]
    /// Said by the phone during a long quiet stretch, taking turns.
    static let stillOnIt = ["Still on it.", "Still working on it.", "Bear with me."]
    static let hindiStillOnIt = ["अभी काम चल रहा है।", "बस थोड़ी देर।", "अभी भी कर रहा हूँ।"]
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

/// Whether the text is (partly) in Devanagari, the script the voice prompt asks Litos to use for Hindi and Hinglish.
func hasDevanagari(_ text: String) -> Bool {
    text.unicodeScalars.contains { (0x0900...0x097F).contains($0.value) }
}

/// How long a pause ends the driver's question (docs/ReadMe_VoiceDriveConversation.md §5.2). Voice agents decide from
/// what was said, not only from silence: a sentence that looks finished ends sooner, one that ends in a word that
/// means more is coming ("and", "the", "aur") waits the full time, and an opener the driver is thinking after
/// ("okay", "accha", "ab", "so", "um") waits longer still (2026-12-17: "Okay ab aaj" was sent mid-thought).
enum EndOfSpeech {
    static let quick: TimeInterval = 0.8
    static let full: TimeInterval = 1.4
    static let longer: TimeInterval = 2.0

    private static let moreComing: Set<String> = [
        // English
        "and", "but", "or", "because", "then", "the", "a", "an", "to", "of", "for", "with", "in", "on", "at",
        "from", "about", "is", "are", "was", "my", "your", "what", "which", "if", "that",
        "like", "also", "please", "can", "could", "would", "will", "should", "how", "where", "when", "why", "who",
        // Hinglish as iOS writes it in Latin, and in Devanagari
        "aur", "ki", "ke", "ka", "ko", "ya", "lekin", "par", "mein", "se", "jo", "kya",
        "और", "कि", "के", "का", "को", "या", "लेकिन", "पर", "में", "से", "जो", "क्या",
    ]

    /// Words people say while working out what to ask next.
    private static let openers: Set<String> = [
        "okay", "ok", "so", "well", "now", "um", "uh", "er", "hmm", "right", "alright", "yeah",
        "accha", "acha", "achha", "ab", "toh", "matlab", "haan", "han", "aaj", "kal", "suno", "dekho",
        "अच्छा", "अब", "तो", "मतलब", "हाँ", "आज", "कल",
    ]

    /// The pause that ends a question whose transcript so far is `text`.
    static func pause(after text: String, quickEnabled: Bool = true) -> TimeInterval {
        guard quickEnabled else { return full }
        let words = text.lowercased()
            .components(separatedBy: CharacterSet.whitespacesAndNewlines)
            .map { $0.trimmingCharacters(in: CharacterSet.punctuationCharacters.union(CharacterSet(charactersIn: "।॥"))) }
            .filter { !$0.isEmpty }
        guard let last = words.last else { return full }
        if openers.contains(last) { return longer }
        if words.count < 2 || moreComing.contains(last) { return full }
        return quick
    }
}

/// Whether the driver spoke Hindi or Hinglish, so the phone's own lines match. iOS's en-IN recogniser writes Hinglish
/// in Latin letters ("aur kal ka weather"), so common Hindi words count as well as Devanagari.
enum Hinglish {
    private static let words: Set<String> = [
        "hai", "hain", "kya", "ka", "ki", "ke", "ko", "mein", "mujhe", "aap", "aapko", "kal", "aaj", "aur", "bhi",
        "nahi", "nahin", "kaise", "kitna", "kitne", "kaun", "kahan", "kab", "kyun", "karo", "kariye", "karein", "kar",
        "bataye", "batao", "batayein", "chahiye", "sakte", "sakta", "sakti", "hoon", "tha", "thi", "raha", "rahi",
        "rahe", "wala", "wali", "accha", "acha", "achha", "theek", "haan", "ji", "yeh", "woh", "ye", "wo", "iska",
        "uska", "mera", "meri", "mere", "tumhara", "apna", "sabse", "kuch", "bahut", "abhi", "phir", "toh", "lekin",
        "matlab", "kyunki", "jo", "se", "kaisa", "kaisi", "denge", "dijiye", "bana", "banao", "chalenge",
    ]

    static func looksHindi(_ text: String) -> Bool {
        if hasDevanagari(text) { return true }
        let tokens = text.lowercased()
            .components(separatedBy: CharacterSet.letters.inverted)
            .filter { !$0.isEmpty }
        guard !tokens.isEmpty else { return false }
        let hits = tokens.filter { words.contains($0) }.count
        return hits >= 2 || (hits == 1 && tokens.count <= 3)
    }
}

/// Names from Litos's answers, kept as hints for the speech recogniser (2026-12-17: "NIFT Raebareli" was heard as
/// "nifty dry Bareilly" and "NIFT Drive Bareilly" in the follow-up questions). A name is a run of capitalised words, an
/// acronym, or a capitalised word inside a sentence; a capitalised word that only starts a sentence is just grammar.
final class SpeechHints: @unchecked Sendable {
    static let limit = 50
    private let lock = NSLock()
    private var hints: [String] = []

    /// Most recent first.
    var current: [String] { lock.withLock { hints } }

    func add(from text: String) {
        let found = Self.names(in: text)
        guard !found.isEmpty else { return }
        lock.withLock {
            for name in found.reversed() {
                hints.removeAll { $0.caseInsensitiveCompare(name) == .orderedSame }
                hints.insert(name, at: 0)
            }
            if hints.count > Self.limit { hints.removeLast(hints.count - Self.limit) }
        }
    }

    private static let titles: Set<String> = ["dr", "prof", "mr", "mrs", "ms", "st", "sr", "jr", "mt", "smt", "shri"]
    private static let notNames: Set<String> = [
        "i", "i'm", "i'll", "i've", "i'd", "the", "a", "an", "it", "it's", "its", "yes", "no", "okay", "ok", "that",
        "that's", "this", "there", "there's", "these", "those", "what", "what's", "want", "here", "here's", "and", "but",
        "so", "if", "some", "sure", "got", "let", "let's", "tell", "just", "also", "then", "when", "where", "why", "how",
        "who", "which", "anything", "you", "your", "you're", "we", "they", "he", "she", "hi", "hello", "sorry", "my",
        "our", "their", "his", "her", "for", "in", "on", "at", "to", "of", "with", "from", "by", "as", "or", "not", "all",
    ]

    static func names(in text: String) -> [String] {
        var found: [String] = []
        var run: [String] = []
        var runAtSentenceStart = false
        var atSentenceStart = true

        func flush() {
            defer { run = [] }
            var words = run
            while let first = words.first, notNames.contains(first.lowercased()) { words.removeFirst() }
            guard !words.isEmpty else { return }
            let acronym = words.count == 1 && words[0].count >= 2 && words[0] == words[0].uppercased()
            if runAtSentenceStart && run.count == 1 && !acronym { return }
            found.append(words.joined(separator: " "))
            if words.count > 1 { found += words.filter { $0.count >= 4 } }
        }

        for raw in text.split(whereSeparator: { $0.isWhitespace }) {
            let bare = raw.trimmingCharacters(in: CharacterSet(charactersIn: "\"'“”‘’()[]{}«»"))
            let endsSentence = bare.last.map { ".!?…".contains($0) } ?? false
            let endsClause = bare.last.map { ",;:".contains($0) } ?? false
            var token = bare.trimmingCharacters(in: CharacterSet.punctuationCharacters.union(.symbols))
            for suffix in ["'s", "’s"] where token.hasSuffix(suffix) { token = String(token.dropLast(2)) }
            let lower = token.lowercased()
            let initial = token.count == 1 && token.first!.isUppercase
            let isTitle = titles.contains(lower)
            let capitalised = token.count >= 2 && token.first!.isUppercase && !isTitle
                && !token.contains(where: { $0.isNumber })

            if capitalised {
                if run.isEmpty { runAtSentenceStart = atSentenceStart }
                run.append(token)
            } else if initial && !run.isEmpty {
                run.append(token) // "Jonalee D. Bajpai"
            } else {
                flush()
            }
            if endsSentence && !isTitle && !initial {
                flush()
                atSentenceStart = true
            } else if endsClause {
                flush() // "Raebareli, Uttar Pradesh" is two names
                atSentenceStart = false
            } else if !token.isEmpty {
                atSentenceStart = false
            }
        }
        flush()
        return found
    }
}

/// "Stop", "never mind", "bas", "ruko" on their own: the driver wants Litos to stop, not to be asked something.
/// Never sent to Litos as a question (§5.4).
enum StopPhrase {
    private static let phrases: Set<String> = [
        "stop", "stop it", "stop talking", "cancel", "cancel that", "never mind", "nevermind", "forget it", "that's enough",
        "enough", "shut up", "quiet", "be quiet", "okay stop", "ok stop", "no stop", "thank you", "thanks", "that's all",
        "bas", "bas karo", "ruko", "ruk jao", "rehne do", "chhodo", "chodo", "chup", "theek hai bas",
        "बस", "बस करो", "रुको", "रुक जाओ", "रहने दो", "छोड़ो", "चुप",
    ]

    static func matches(_ heard: String) -> Bool {
        let cleaned = heard.lowercased()
            .components(separatedBy: CharacterSet.punctuationCharacters.union(CharacterSet(charactersIn: "।॥")).subtracting(CharacterSet(charactersIn: "'")))
            .joined()
            .split(whereSeparator: { $0.isWhitespace })
            .joined(separator: " ")
        return phrases.contains(cleaned)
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
