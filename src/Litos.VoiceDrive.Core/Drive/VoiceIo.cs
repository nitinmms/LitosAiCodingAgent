namespace Litos.VoiceDrive.Core.Drive;

/// <summary>
/// What a drive needs of the phone around the live conversation itself (<see cref="Realtime.IRealtimeAudio"/>): the wake
/// word, the car's hands-free link, and tones. Android implements it with AudioRecord + openWakeWord and the car's
/// Bluetooth link; tests and the CLI with scripts and the console.
/// </summary>
public interface IVoiceIo
{
    /// <summary>
    /// Listens silently (no beeps, no audio focus, so car music keeps playing) until the wake word is heard.
    /// The microphone is released before this returns, so the live session can take it.
    /// </summary>
    Task WaitForWakeWordAsync(CancellationToken ct);

    /// <summary>Switches speech in and out to the car's hands-free link (the car shows a "call"). A no-op if already on.</summary>
    Task UseCarAudioAsync(CancellationToken ct);

    /// <summary>Ends the hands-free link so car music comes back. A no-op if it is off.</summary>
    void ReleaseCarAudio();

    void PlayTone(DriveTone tone);
}

public enum DriveTone
{
    /// <summary>The wake word was heard: the driver can talk now.</summary>
    Thinking,

    /// <summary>Litos is still working and nothing has been heard for a while.</summary>
    StillWorking,

    /// <summary>The wake word was heard but a conversation couldn't be opened.</summary>
    Unavailable,

    /// <summary>Stood by when the driver said so: nothing is heard until the wake word.</summary>
    Sleeping,

    /// <summary>A reminder is due: a conversation opens to say it.</summary>
    Reminder,
}

/// <summary>What the app tells the driver on its own behalf (the live model says it), in one place.</summary>
public static class SpokenLines
{
    /// <summary>Once a file Litos sent is saved on the phone: "I've saved the PDF tic tac toe strategy to your phone."</summary>
    public static string FileSaved(string fileName)
    {
        var title = Title(fileName);
        return title.Length == 0 ? $"I've saved a {Kind(fileName)} to your phone." : $"I've saved the {Kind(fileName)} {title} to your phone.";
    }

    /// <summary>When a file the driver shared can't be talked about, and why.</summary>
    public static string ShareFailed(string fileName, string problem) => $"The {Kind(fileName)} {Title(fileName)} you shared couldn't be read. {problem}";

    static string Title(string fileName) => Path.GetFileNameWithoutExtension(fileName).Replace('_', ' ').Replace('-', ' ').Trim();

    static string Kind(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "PDF",
        ".xlsx" or ".xls" or ".csv" => "spreadsheet",
        ".docx" or ".doc" or ".md" or ".txt" => "document",
        ".pptx" or ".ppt" => "presentation",
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" => "picture",
        ".weblink" => "link to",
        _ => "file",
    };
}
