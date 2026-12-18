namespace Litos.VoiceDrive.Core.Drive;

/// <summary>
/// The phone's ears and mouth, as the conversation flow sees them. Android implements it with AudioRecord +
/// openWakeWord, SpeechRecognizer, TextToSpeech and the car's Bluetooth hands-free link; tests and the CLI
/// implement it with scripts and the console.
/// </summary>
public interface IVoiceIo
{
    /// <summary>
    /// Listens silently (no beeps, no audio focus, so car music keeps playing) until the wake word is heard.
    /// The microphone is released before this returns, so <see cref="ListenAsync"/> can take it.
    /// </summary>
    Task WaitForWakeWordAsync(CancellationToken ct);

    /// <summary>
    /// Recognises one utterance. Null when nobody started speaking within <paramref name="startTimeout"/>
    /// or nothing intelligible was said. Throws <see cref="SpeechUnavailableException"/> when recognition couldn't
    /// start at all (after its own retry), so the drive can say so instead of "Sorry, I didn't catch that".
    /// </summary>
    Task<string?> ListenAsync(ListenFrom from, TimeSpan startTimeout, CancellationToken ct);

    /// <summary>Speaks one line and completes when it has been spoken. Cancelling stops it mid-word.</summary>
    Task SpeakAsync(string text, CancellationToken ct);

    /// <summary>Switches speech in and out to the car's hands-free link (the car shows a "call"). A no-op if already on.</summary>
    Task UseCarAudioAsync(CancellationToken ct);

    /// <summary>Ends the hands-free link so car music comes back. A no-op if it is off.</summary>
    void ReleaseCarAudio();

    void PlayTone(DriveTone tone);

    /// <summary>
    /// Barge-in (docs/ReadMe_VoiceDriveConversation.md §5.4): listens for the wake word while a turn is running, Litos
    /// talking or working, and completes when the driver says it. Never completes (until cancelled) where that is off
    /// or impossible, which is the default. Takes the microphone only while it runs.
    /// </summary>
    Task WaitForBargeInAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

    /// <summary>
    /// Names the next listens should expect (recent names from Litos's answers), most recent first, for recognisers that
    /// take hints, so "NIFT Raebareli" isn't heard as "nifty dry Bareilly". Ignored by default.
    /// </summary>
    void UseSpeechHints(IReadOnlyList<string> hints) { }
}

public enum ListenFrom
{
    /// <summary>Straight after the wake word, on the phone's microphone, to catch "…, what's the total" in one breath.</summary>
    PhoneAfterWakeWord,

    /// <summary>On the car's hands-free microphone, after "Yes?" or as a follow-up.</summary>
    Car,
}

public enum DriveTone
{
    /// <summary>The PC has the question (ack arrived).</summary>
    Thinking,

    /// <summary>The PC is still working and has said nothing for a while.</summary>
    StillWorking,

    /// <summary>Speech recognition couldn't start: the wake word was heard but the question can't be.</summary>
    Unavailable,

    /// <summary>Live mode stood by when the driver said so: nothing is heard until the wake word.</summary>
    Sleeping,
}

/// <summary>
/// Speech recognition couldn't start at all (2026-12-17: the wake word worked, then "Yes?", "Sorry, I didn't catch that"
/// and silence, every time). Not "nobody spoke": the driver gets told.
/// </summary>
public sealed class SpeechUnavailableException(string reason) : Exception($"Speech recognition couldn't start: {reason}");

public enum DriveState { Stopped, Waiting, Listening, Sending, Working, Speaking }

public enum DriveEventKind
{
    State,
    WakeWord,
    You,
    Litos,
    Tool,
    /// <summary>Something the phone itself said or noticed: "isn't answering", "stopped", signal trouble.</summary>
    Notice,
    PcOnline,
    PcOffline,
}

public sealed record DriveEvent(DateTimeOffset At, DriveEventKind Kind, string? Text = null, DriveState? State = null, TimeSpan? Latency = null);

/// <summary>Timing rules from docs/ReadMe_VoiceDrive.md §5, plus the conversation's listening windows.</summary>
public sealed record DriveSettings
{
    /// <summary>How long to wait for speech straight after the wake word before asking "Yes?".</summary>
    public TimeSpan AfterWakeWordStart { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long to wait for speech after "Yes?" or after an interruption.</summary>
    public TimeSpan ListenStart { get; init; } = TimeSpan.FromSeconds(6);

    /// <summary>Follow-ups without the wake word after an answer; zero turns follow-ups off.</summary>
    public TimeSpan FollowUpWindow { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>One SendMessage attempt longer than this counts as a signal problem.</summary>
    public TimeSpan SendAttempt { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan SendRetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Stop retrying a send after this long (the PC drops requests older than 60 s anyway).</summary>
    public TimeSpan SendGiveUp { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>No ack this long after a successful send: "Still trying to reach your computer."</summary>
    public TimeSpan AckSoft { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>No ack this long after a successful send: "Your computer at home isn't answering."</summary>
    public TimeSpan AckHard { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Nothing to say this long after sending: the phone says a short filler itself ("One moment."), once per turn.
    /// Zero turns it off. (docs/ReadMe_VoiceDriveConversation.md §5.1)
    /// </summary>
    public TimeSpan FillerAfter { get; init; } = TimeSpan.FromMilliseconds(1200);

    /// <summary>
    /// Once the PC has the question, no gap longer than this without a sound: a tone, and every second time a short
    /// spoken line ("Still on it.") instead. Any reply from the PC starts the gap again.
    /// </summary>
    public TimeSpan StillWorkingEvery { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>The phone stops waiting this long after sending; the PC keeps working.</summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromMinutes(3);

    public TimeSpan PingTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan PollRetryDelay { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>Everything the phone says on its own behalf, in one place.</summary>
public static class SpokenLines
{
    public const string Yes = "Yes?";
    public const string DidNotCatch = "Sorry, I didn't catch that.";
    public const string SignalTrouble = "I'm having trouble with the signal, I'll keep trying.";
    public const string CouldNotSend = "I couldn't get that to your computer. The signal's too weak, try again in a bit.";
    public const string StillTrying = "Still trying to reach your computer.";
    public const string NotAnswering = "Your computer at home isn't answering.";
    public const string TakingAWhile = "This is taking a while. I'll keep going; ask me later.";

    /// <summary>Said once a file Litos sent is saved on the phone: "I've saved the PDF tic tac toe strategy to your phone."</summary>
    public static string FileSaved(string fileName)
    {
        var title = Path.GetFileNameWithoutExtension(fileName).Replace('_', ' ').Replace('-', ' ').Trim();
        var kind = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".pdf" => "PDF",
            ".xlsx" or ".xls" or ".csv" => "spreadsheet",
            ".docx" or ".doc" or ".md" or ".txt" => "document",
            ".pptx" or ".ppt" => "presentation",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" => "picture",
            _ => "file",
        };
        return title.Length == 0 ? $"I've saved a {kind} to your phone." : $"I've saved the {kind} {title} to your phone.";
    }

    /// <summary>Shown and logged, never spoken: the call has the car's audio.</summary>
    public const string PausedForCall = "Paused for a phone call.";

    /// <summary>Said once per breakdown when speech recognition can't start; after that a tone.</summary>
    public const string SpeechUnavailable = "Sorry, I can't understand speech right now. Speech recognition isn't working on this phone.";

    /// <summary>Said when the driver ends the conversation with "stop" or "never mind".</summary>
    public const string Okay = "Okay.";

    /// <summary>Shown when the driver cut Litos off with the wake word.</summary>
    public const string Interrupted = "Interrupted.";

    /// <summary>Said by the phone itself when the PC has nothing to say yet, taking turns. Hindi ones for a Hindi question.</summary>
    public static readonly string[] Fillers = ["One moment.", "Let me check.", "Sure, give me a second."];
    public static readonly string[] HindiFillers = ["एक सेकंड।", "अभी देखता हूँ।", "हाँ, एक मिनट।"];

    /// <summary>Said by the phone during a long quiet stretch, taking turns.</summary>
    public static readonly string[] StillOnIt = ["Still on it.", "Still working on it.", "Bear with me."];
    public static readonly string[] HindiStillOnIt = ["अभी काम चल रहा है।", "बस थोड़ी देर।", "अभी भी कर रहा हूँ।"];

    /// <summary>Whether the text is (partly) in Devanagari, the script the voice prompt asks Litos to use for Hindi and Hinglish.</summary>
    public static bool HasDevanagari(string? text) => text is not null && text.Any(c => c is >= '\u0900' and <= '\u097F');
}

/// <summary>
/// Names from Litos's answers, kept as hints for the speech recogniser (2026-12-17: "NIFT Raebareli" was heard as
/// "nifty dry Bareilly" in the follow-up questions). A name is a run of capitalised words, an acronym, or a capitalised
/// word inside a sentence; a capitalised word that only starts a sentence is just grammar. Mirrors the iPhone app.
/// </summary>
public sealed class SpeechHints
{
    public const int Limit = 50;
    readonly object _gate = new();
    readonly List<string> _hints = [];

    /// <summary>Most recent first.</summary>
    public IReadOnlyList<string> Current { get { lock (_gate) return _hints.ToArray(); } }

    public void Add(string? text)
    {
        var found = Names(text);
        if (found.Count == 0) return;
        lock (_gate)
        {
            for (var i = found.Count - 1; i >= 0; i--)
            {
                _hints.RemoveAll(h => string.Equals(h, found[i], StringComparison.OrdinalIgnoreCase));
                _hints.Insert(0, found[i]);
            }
            if (_hints.Count > Limit) _hints.RemoveRange(Limit, _hints.Count - Limit);
        }
    }

    static readonly HashSet<string> Titles = new(StringComparer.Ordinal) { "dr", "prof", "mr", "mrs", "ms", "st", "sr", "jr", "mt", "smt", "shri" };

    static readonly HashSet<string> NotNames = new(StringComparer.Ordinal)
    {
        "i", "i'm", "i'll", "i've", "i'd", "the", "a", "an", "it", "it's", "its", "yes", "no", "okay", "ok", "that",
        "that's", "this", "there", "there's", "these", "those", "what", "what's", "want", "here", "here's", "and", "but",
        "so", "if", "some", "sure", "got", "let", "let's", "tell", "just", "also", "then", "when", "where", "why", "how",
        "who", "which", "anything", "you", "your", "you're", "we", "they", "he", "she", "hi", "hello", "sorry", "my",
        "our", "their", "his", "her", "for", "in", "on", "at", "to", "of", "with", "from", "by", "as", "or", "not", "all",
    };

    const string Quotes = "\"'“”‘’()[]{}«»";

    public static IReadOnlyList<string> Names(string? text)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return found;
        var run = new List<string>();
        var runAtSentenceStart = false;
        var atSentenceStart = true;

        void Flush()
        {
            var words = run.SkipWhile(w => NotNames.Contains(w.ToLowerInvariant())).ToList();
            var whole = run.Count;
            run = [];
            if (words.Count == 0) return;
            var acronym = words.Count == 1 && words[0].Length >= 2 && words[0] == words[0].ToUpperInvariant();
            if (runAtSentenceStart && whole == 1 && !acronym) return;
            found.Add(string.Join(' ', words));
            if (words.Count > 1) found.AddRange(words.Where(w => w.Length >= 4));
        }

        foreach (var raw in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var bare = raw.Trim(Quotes.ToCharArray());
            var last = bare.Length > 0 ? bare[^1] : ' ';
            var endsSentence = last is '.' or '!' or '?' or '…';
            var endsClause = last is ',' or ';' or ':';
            var token = new string(bare.SkipWhile(c => !char.IsLetterOrDigit(c)).ToArray());
            token = new string(token.Reverse().SkipWhile(c => !char.IsLetterOrDigit(c)).Reverse().ToArray());
            foreach (var suffix in new[] { "'s", "’s" })
                if (token.EndsWith(suffix, StringComparison.Ordinal)) token = token[..^2];
            var lower = token.ToLowerInvariant();
            var initial = token.Length == 1 && char.IsUpper(token[0]);
            var isTitle = Titles.Contains(lower);
            var capitalised = token.Length >= 2 && char.IsUpper(token[0]) && !isTitle && !token.Any(char.IsDigit);

            if (capitalised)
            {
                if (run.Count == 0) runAtSentenceStart = atSentenceStart;
                run.Add(token);
            }
            else if (initial && run.Count > 0)
            {
                run.Add(token); // "Jonalee D. Bajpai"
            }
            else
            {
                Flush();
            }

            if (endsSentence && !isTitle && !initial)
            {
                Flush();
                atSentenceStart = true;
            }
            else if (endsClause)
            {
                Flush(); // "Raebareli, Uttar Pradesh" is two names
                atSentenceStart = false;
            }
            else if (token.Length > 0)
            {
                atSentenceStart = false;
            }
        }
        Flush();
        return found;
    }
}

/// <summary>
/// "Stop", "never mind", "bas", "ruko" on their own: the driver wants Litos to stop, not to be asked something.
/// Never sent to Litos as a question (docs/ReadMe_VoiceDriveConversation.md §5.4).
/// </summary>
public static class StopPhrase
{
    static readonly HashSet<string> Phrases = new(StringComparer.Ordinal)
    {
        "stop", "stop it", "stop talking", "cancel", "cancel that", "never mind", "nevermind", "forget it", "that's enough",
        "enough", "shut up", "quiet", "be quiet", "okay stop", "ok stop", "no stop", "thank you", "thanks", "that's all",
        "bas", "bas karo", "ruko", "ruk jao", "rehne do", "chhodo", "chodo", "chup", "theek hai bas",
        "बस", "बस करो", "रुको", "रुक जाओ", "रहने दो", "छोड़ो", "चुप",
    };

    public static bool Matches(string? heard)
    {
        if (string.IsNullOrWhiteSpace(heard)) return false;
        var kept = new string(heard.ToLowerInvariant()
            .Where(c => c == '\'' || !(char.IsPunctuation(c) || c is '।' or '॥'))
            .ToArray());
        var cleaned = string.Join(' ', kept.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Phrases.Contains(cleaned);
    }
}

/// <summary>
/// How long a pause ends the driver's question (docs/ReadMe_VoiceDriveConversation.md §5.2). Voice agents decide from
/// what was said, not only from silence: a sentence that looks finished ends sooner, one that ends in a word that
/// means more is coming ("and", "the", "aur") waits the full time, and an opener the driver is thinking after
/// ("okay", "accha", "ab", "so", "um") waits longer still (2026-12-17: "Okay ab aaj" was sent mid-thought).
/// </summary>
public static class EndOfSpeech
{
    public static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(800);
    public static readonly TimeSpan Full = TimeSpan.FromMilliseconds(1400);
    public static readonly TimeSpan Longer = TimeSpan.FromMilliseconds(2000);

    static readonly HashSet<string> MoreComing = new(StringComparer.Ordinal)
    {
        // English
        "and", "but", "or", "because", "then", "the", "a", "an", "to", "of", "for", "with", "in", "on", "at",
        "from", "about", "is", "are", "was", "my", "your", "what", "which", "if", "that",
        "like", "also", "please", "can", "could", "would", "will", "should", "how", "where", "when", "why", "who",
        // Hinglish as the recogniser writes it in Latin, and in Devanagari
        "aur", "ki", "ke", "ka", "ko", "ya", "lekin", "par", "mein", "se", "jo", "kya",
        "और", "कि", "के", "का", "को", "या", "लेकिन", "पर", "में", "से", "जो", "क्या",
    };

    /// <summary>Words people say while working out what to ask next.</summary>
    static readonly HashSet<string> Openers = new(StringComparer.Ordinal)
    {
        "okay", "ok", "so", "well", "now", "um", "uh", "er", "hmm", "right", "alright", "yeah",
        "accha", "acha", "achha", "ab", "toh", "matlab", "haan", "han", "aaj", "kal", "suno", "dekho",
        "अच्छा", "अब", "तो", "मतलब", "हाँ", "आज", "कल",
    };

    /// <summary>The pause that ends a question whose transcript so far is <paramref name="text"/>.</summary>
    public static TimeSpan PauseAfter(string? text, bool quickEnabled = true)
    {
        if (!quickEnabled || string.IsNullOrWhiteSpace(text)) return Full;
        var words = text.ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim(PunctuationAndDandas))
            .Where(w => w.Length > 0)
            .ToList();
        if (words.Count == 0) return Full;
        if (Openers.Contains(words[^1])) return Longer;
        if (words.Count < 2 || MoreComing.Contains(words[^1])) return Full;
        return Quick;
    }

    static readonly char[] PunctuationAndDandas = ['.', ',', '?', '!', ';', ':', '"', '\'', '…', '-', '।', '॥', '(', ')'];
}

/// <summary>
/// Whether the driver spoke Hindi or Hinglish, so the phone's own lines match. The en-IN recogniser writes Hinglish in
/// Latin letters ("aur kal ka weather"), so common Hindi words count as well as Devanagari.
/// </summary>
public static class Hinglish
{
    static readonly HashSet<string> Words = new(StringComparer.Ordinal)
    {
        "hai", "hain", "kya", "ka", "ki", "ke", "ko", "mein", "mujhe", "aap", "aapko", "kal", "aaj", "aur", "bhi",
        "nahi", "nahin", "kaise", "kitna", "kitne", "kaun", "kahan", "kab", "kyun", "karo", "kariye", "karein", "kar",
        "bataye", "batao", "batayein", "chahiye", "sakte", "sakta", "sakti", "hoon", "tha", "thi", "raha", "rahi",
        "rahe", "wala", "wali", "accha", "acha", "achha", "theek", "haan", "ji", "yeh", "woh", "ye", "wo", "iska",
        "uska", "mera", "meri", "mere", "tumhara", "apna", "sabse", "kuch", "bahut", "abhi", "phir", "toh", "lekin",
        "matlab", "kyunki", "jo", "se", "kaisa", "kaisi", "denge", "dijiye", "bana", "banao", "chalenge",
    };

    public static bool LooksHindi(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (SpokenLines.HasDevanagari(text)) return true;
        var tokens = new string(text.ToLowerInvariant().Select(c => char.IsLetter(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;
        var hits = tokens.Count(Words.Contains);
        return hits >= 2 || (hits == 1 && tokens.Length <= 3);
    }
}
