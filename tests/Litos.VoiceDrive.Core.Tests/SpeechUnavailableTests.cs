using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Drive;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>
/// 2026-12-17: the wake word worked, then "Yes?", "Sorry, I didn't catch that" and silence, every time, because speech
/// recognition couldn't start. The driver is now told once, and after that hears a tone. Mirrors the iPhone app's
/// SpeechUnavailableTests.swift.
/// </summary>
public sealed partial class DriveSessionTests
{
    const string Broken = FakeVoiceIo.Broken;

    [Fact]
    public async Task CantListenAfterTheWakeWord_SaysSo_InsteadOfYesAndDidNotCatch()
    {
        await using var drive = new Drive().Start();
        drive.Io.WillHear(Broken);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.SpeechUnavailable], drive.Io.Spoken);
        Assert.Empty(drive.Queue.Turns);
        Assert.Contains(drive.Events, e => e.Kind == DriveEventKind.Notice && e.Text == SpokenLines.SpeechUnavailable);
    }

    [Fact]
    public async Task SpeechStillUnavailable_JustATone()
    {
        await using var drive = new Drive().Start();
        drive.Io.WillHear(Broken, Broken);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();
        drive.Io.SayWakeWord();
        await drive.BackToWaiting(wakeWaits: 3);

        Assert.Equal([SpokenLines.SpeechUnavailable], drive.Io.Spoken);
        Assert.Single(drive.Io.Script, s => s == "tone Unavailable");
    }

    [Fact]
    public async Task OnceSpeechWorksAgain_ANewBreakdownIsAnnouncedAgain()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Fine."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear(Broken, "it works now", null, Broken);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();
        drive.Io.SayWakeWord();
        await drive.BackToWaiting(wakeWaits: 3);
        drive.Io.SayWakeWord();
        await drive.BackToWaiting(wakeWaits: 4);

        Assert.Equal([SpokenLines.SpeechUnavailable, "Fine.", SpokenLines.SpeechUnavailable], drive.Io.Spoken);
    }

    [Fact]
    public async Task FollowUpCantListen_SaysSoAfterTheAnswer()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Sunny."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("weather", Broken);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["Sunny.", SpokenLines.SpeechUnavailable], drive.Io.Spoken);
    }

    [Fact]
    public async Task YesAndDidNotCatch_AreNowShownAndLogged()
    {
        await using var drive = new Drive().Start();
        drive.Io.WillHear(null, null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.Yes, SpokenLines.DidNotCatch], drive.Io.Spoken);
        Assert.Contains(drive.Events, e => e.Kind == DriveEventKind.Notice && e.Text == SpokenLines.Yes);
        Assert.Contains(drive.Events, e => e.Kind == DriveEventKind.Notice && e.Text == SpokenLines.DidNotCatch);
    }
}
