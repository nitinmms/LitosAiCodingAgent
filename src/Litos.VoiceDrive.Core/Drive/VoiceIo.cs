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
    /// or nothing intelligible was said.
    /// </summary>
    Task<string?> ListenAsync(ListenFrom from, TimeSpan startTimeout, CancellationToken ct);

    /// <summary>Speaks one line and completes when it has been spoken. Cancelling stops it mid-word.</summary>
    Task SpeakAsync(string text, CancellationToken ct);

    /// <summary>Switches speech in and out to the car's hands-free link (the car shows a "call"). A no-op if already on.</summary>
    Task UseCarAudioAsync(CancellationToken ct);

    /// <summary>Ends the hands-free link so car music comes back. A no-op if it is off.</summary>
    void ReleaseCarAudio();

    void PlayTone(DriveTone tone);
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
}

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

    /// <summary>A "still working" tone after this long without anything to say, repeating.</summary>
    public TimeSpan StillWorkingEvery { get; init; } = TimeSpan.FromSeconds(15);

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
}
