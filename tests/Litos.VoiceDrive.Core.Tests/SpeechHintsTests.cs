using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Drive;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>
/// 2026-12-17: "NIFT Raebareli" was heard as "nifty dry Bareilly". Names from Litos's answers now go to the recogniser.
/// Mirrors the iPhone app's SpeechHintsTests.swift.
/// </summary>
public sealed partial class DriveSessionTests
{
    [Fact]
    public void SpeechHints_NamesFromAnAnswer()
    {
        var names = SpeechHints.Names("NIFT Raebareli is the National Institute of Fashion Technology campus in Raebareli, Uttar Pradesh.");
        foreach (var expected in new[] { "NIFT Raebareli", "National Institute", "Fashion Technology", "Raebareli", "Uttar Pradesh" })
            Assert.Contains(expected, names);
    }

    [Fact]
    public void SpeechHints_TitlesAndInitialsStayWithTheName()
    {
        var names = SpeechHints.Names("The current director is Prof. Dr. Jonalee D. Bajpai, who took over in July.");
        Assert.Contains("Jonalee D Bajpai", names);
        Assert.Contains("July", names);
        Assert.DoesNotContain("The", names);
        Assert.DoesNotContain("Prof", names);
    }

    [Fact]
    public void SpeechHints_CapitalisedSentenceStartsAreNotNames() =>
        Assert.Empty(SpeechHints.Names("Students rely on e-rickshaws. Older listings still show it. Yes, it does. Want the dates?"));

    [Fact]
    public void SpeechHints_NamesInsideSentences_AcronymsAndPossessives() =>
        Assert.Equal(["BBC", "Noori", "RBI"], SpeechHints.Names("Make it about Noori's walk. RBI raised the rate, said the BBC.").Order());

    [Fact]
    public void SpeechHints_DevanagariHasNoNames() =>
        Assert.Empty(SpeechHints.Names("आपको गुलाब का फूल सबसे ज़्यादा पसंद है।"));

    [Fact]
    public void SpeechHints_MostRecentFirst_NoDuplicates_AndLimited()
    {
        var hints = new SpeechHints();
        hints.Add("It is near Lucknow and Kanpur.");
        hints.Add("Closer to Lucknow than Delhi.");
        Assert.Equal(["Lucknow", "Delhi", "Kanpur"], hints.Current);
        const string letters = "abcdefghijklmnopqrstuvwxyz";
        for (var i = 0; i < 60; i++) hints.Add($"Ask about Town{letters[i / 26]}{letters[i % 26]} now.");
        Assert.Equal(SpeechHints.Limit, hints.Current.Count);
    }

    [Fact]
    public async Task TheFollowUpListenGetsTheNamesFromTheAnswer()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "NIFT Raebareli is in Uttar Pradesh."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("tell me about nifty", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        var perListen = drive.Io.HintsPerListen;
        Assert.Empty(perListen[0]); // nothing known yet for the first question
        Assert.Contains("NIFT Raebareli", perListen[^1]);
        Assert.Contains("Uttar Pradesh", perListen[^1]);
    }
}
