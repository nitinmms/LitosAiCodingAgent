using System.Text.RegularExpressions;

namespace Litos.VoiceDrive.Core.Drive;

/// <summary>
/// The wake word said again where a question was expected. In the 2026-12-16 car test the app was already listening
/// and heard just "hey Jarvis"; that went to Litos as the question and took 15 s to come back as "Hey! I'm here".
/// A leading wake phrase is dropped from what was heard; if nothing is left, the drive asks "Yes?" itself.
/// Covers how Android's recogniser writes it ("hey Jarvis", "Hey Jarvis,", "ok jarvis", "a Jarvis", "hey javis").
/// </summary>
public static partial class WakePhrase
{
    [GeneratedRegex(@"^\W*(?:(?:hey|hi|hay|hai|ok|okay|a|hello)\W+)?(?:jarvis|jarvi|javis|jervis|jarvish|jarwis)\b\W*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Leading();

    /// <summary>What was heard without a leading wake phrase; empty if that was all.</summary>
    public static string Strip(string heard) => Leading().Replace(heard, "", 1).Trim();
}
