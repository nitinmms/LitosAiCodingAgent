using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Drive;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>
/// docs/ReadMe_VoiceDriveConversation.md §5.4: "Hey Jarvis" while Litos talks cuts it off; "stop" ends there.
/// Mirrors the iPhone app's BargeInTests.swift.
/// </summary>
public sealed partial class DriveSessionTests
{
    [Fact]
    public async Task WakeWordWhileLitosTalks_CutsItOff_CancelsOnThePc_AndTakesTheNextQuestion()
    {
        await using var drive = new Drive().Start();
        drive.Io.SpeakTime = TimeSpan.FromMilliseconds(400);
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "A very long answer."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("first question", "what about tomorrow", null);

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Io.Spoken.Contains("A very long answer."), "the answer starts");
        drive.Io.SayWakeWordWhileLitosTalks();
        await drive.BackToWaiting();

        var script = drive.Io.Script.ToList();
        var answer = script.IndexOf("say: A very long answer.");
        Assert.Equal(["barge-in", "speech cut off"], script.Skip(answer + 1).Take(2).Order());
        Assert.Equal("listen Car: what about tomorrow", script[answer + 3]); // no "Yes?": the driver is already talking
        var turns = drive.Queue.Turns.ToList();
        Assert.Equal(["first question", "what about tomorrow"], turns.Select(t => t.Text));
        await Wait.Until(() => drive.Queue.Sent.Any(r => r.Type == VoiceRequestTypes.Cancel), "cancel sent");
        Assert.Equal([turns[0].TurnId], drive.Queue.Sent.Where(r => r.Type == VoiceRequestTypes.Cancel).Select(r => r.TurnId));
        Assert.Contains(drive.Events, e => e.Kind == DriveEventKind.Notice && e.Text == SpokenLines.Interrupted);
    }

    [Fact]
    public async Task StopAfterBargeIn_EndsTheConversation_WithoutAskingLitos()
    {
        await using var drive = new Drive().Start();
        drive.Io.SpeakTime = TimeSpan.FromMilliseconds(400);
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "A very long answer."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("first question", "stop");

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Io.Spoken.Contains("A very long answer."), "the answer starts");
        drive.Io.SayWakeWordWhileLitosTalks();
        await drive.BackToWaiting();

        Assert.Equal(["first question"], drive.Queue.Turns.Select(t => t.Text));
        Assert.Equal(SpokenLines.Okay, drive.Io.Spoken.Last());
        Assert.DoesNotContain("listen Car: (silence)", drive.Io.Script); // straight back to waiting
    }

    [Fact]
    public async Task StopAsAFollowUp_IsNotSentToLitos()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Sure."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("what's the time", "never mind");

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["what's the time"], drive.Queue.Turns.Select(t => t.Text));
        Assert.Equal(["Sure.", SpokenLines.Okay], drive.Io.Spoken);
    }

    [Fact]
    public async Task NoBargeIn_TheTurnRunsAsBefore()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Done."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("question", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.DoesNotContain("barge-in", drive.Io.Script);
        Assert.DoesNotContain(drive.Queue.Sent, r => r.Type == VoiceRequestTypes.Cancel);
    }

    [Theory]
    [InlineData("stop", true)]
    [InlineData("Stop.", true)]
    [InlineData("never mind", true)]
    [InlineData("Never mind!", true)]
    [InlineData("bas", true)]
    [InlineData("Ruko", true)]
    [InlineData("बस", true)]
    [InlineData("that's enough", true)]
    [InlineData("thank you", true)]
    [InlineData("stop the music in the kitchen", false)]
    [InlineData("what's the bus timing", false)]
    [InlineData("cancel my 3 pm meeting", false)]
    [InlineData("basket", false)]
    public void StopPhrases(string heard, bool stop) => Assert.Equal(stop, StopPhrase.Matches(heard));
}
