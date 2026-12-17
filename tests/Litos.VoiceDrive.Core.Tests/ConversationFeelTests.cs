using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Drive;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>
/// docs/ReadMe_VoiceDriveConversation.md §5: the phone's own filler, no long silences, <c>notice</c> replies, and the
/// shorter pause after a finished sentence. Mirrors the iPhone app's ConversationFeelTests.swift.
/// </summary>
public sealed partial class DriveSessionTests
{
    /// <summary>Filler after 60 ms; quiet-gap lines far away unless a test wants them. A property: static fields of a
    /// partial class initialise in no set order across files, so `Fast` may not be set yet.</summary>
    static DriveSettings Feel => Fast with
    {
        FillerAfter = TimeSpan.FromMilliseconds(60),
        StillWorkingEvery = TimeSpan.FromSeconds(10),
        GiveUpAfter = TimeSpan.FromSeconds(20),
    };

    /// <summary>Acks at once, then answers after <paramref name="delayMs"/>.</summary>
    static Func<VoiceRequest, FakePhoneQueue, Task> SlowAnswer(int delayMs, string text) => async (request, queue) =>
    {
        queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
        if (request.Type != VoiceRequestTypes.Turn) return;
        await Task.Delay(delayMs);
        queue.Reply(request.TurnId, VoiceReplyTypes.Say, 1, text);
        queue.Reply(request.TurnId, VoiceReplyTypes.Done, 2);
    };

    [Fact]
    public async Task SlowAnswer_PhoneSaysOneFiller_ThenTheAnswer()
    {
        await using var drive = new Drive(Feel).Start();
        drive.Queue.Respond = SlowAnswer(250, "It's sunny.");
        drive.Io.WillHear("what's the weather", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.Fillers[0], "It's sunny."], drive.Io.Spoken);
        var script = drive.Io.Script.ToList();
        Assert.True(script.IndexOf("tone Thinking") < script.IndexOf("say: " + SpokenLines.Fillers[0]));
        Assert.Contains(drive.Events, e => e.Kind == DriveEventKind.Notice && e.Text == SpokenLines.Fillers[0]);
    }

    [Fact]
    public async Task QuickAnswer_NoFiller()
    {
        await using var drive = new Drive(Feel).Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Yes."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("are you there", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["Yes."], drive.Io.Spoken);
    }

    [Fact]
    public async Task ToolLineBeforeTheFillerIsDue_CountsAsTheFirstSound()
    {
        await using var drive = new Drive(Feel).Start();
        drive.Queue.Respond = async (request, queue) =>
        {
            queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
            if (request.Type != VoiceRequestTypes.Turn) return;
            queue.Reply(request.TurnId, VoiceReplyTypes.Tool, 1, "Let me look that up.");
            await Task.Delay(200);
            queue.Reply(request.TurnId, VoiceReplyTypes.Say, 2, "Found it.");
            queue.Reply(request.TurnId, VoiceReplyTypes.Done, 3);
        };
        drive.Io.WillHear("search for it", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["Let me look that up.", "Found it."], drive.Io.Spoken);
    }

    [Fact]
    public async Task FillersTakeTurns()
    {
        await using var drive = new Drive(Feel).Start();
        drive.Queue.Respond = SlowAnswer(200, "Done.");
        drive.Io.WillHear("first", "second", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.Fillers[0], "Done.", SpokenLines.Fillers[1], "Done."], drive.Io.Spoken);
    }

    [Fact]
    public async Task HindiQuestion_GetsAHindiFiller()
    {
        await using var drive = new Drive(Feel).Start();
        drive.Queue.Respond = SlowAnswer(200, "आज धूप है।");
        drive.Io.WillHear("आज मौसम कैसा है", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.HindiFillers[0], "आज धूप है।"], drive.Io.Spoken);
    }

    [Fact]
    public async Task FillersFollowTheLanguageOfTheQuestion_NotOfTheLastAnswer()
    {
        await using var drive = new Drive(Feel).Start();
        drive.Queue.Respond = SlowAnswer(200, "आज धूप है।");
        drive.Io.WillHear("aur kal ka weather", "Give me a poem about rose", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        // Hinglish in Latin letters gets a Hindi filler; an English question after a Hindi answer gets an English one.
        Assert.Equal([SpokenLines.HindiFillers[0], "आज धूप है।", SpokenLines.Fillers[1], "आज धूप है।"], drive.Io.Spoken);
    }

    [Fact]
    public async Task LongQuiet_ToneThenSpokenLine_TakingTurns()
    {
        await using var drive = new Drive(Feel with { FillerAfter = TimeSpan.Zero, StillWorkingEvery = TimeSpan.FromMilliseconds(60) }).Start();
        drive.Queue.Respond = SlowAnswer(290, "Finally.");
        drive.Io.WillHear("slow job", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        var script = drive.Io.Script.ToList();
        var firstTone = script.IndexOf("tone StillWorking");
        var firstLine = script.IndexOf("say: " + SpokenLines.StillOnIt[0]);
        Assert.True(firstTone >= 0 && firstLine >= 0);
        Assert.True(firstTone < firstLine);
        Assert.True(firstLine < script.IndexOf("say: Finally."));
    }

    [Fact]
    public async Task RepliesFromThePc_KeepThePhoneQuiet()
    {
        await using var drive = new Drive(Feel with { StillWorkingEvery = TimeSpan.FromMilliseconds(100) }).Start();
        drive.Queue.Respond = async (request, queue) =>
        {
            queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
            if (request.Type != VoiceRequestTypes.Turn) return;
            for (var seq = 1; seq <= 4; seq++)
            {
                queue.Reply(request.TurnId, VoiceReplyTypes.Tool, seq, $"Step {seq}.");
                await Task.Delay(50);
            }
            queue.Reply(request.TurnId, VoiceReplyTypes.Done, 5);
        };
        drive.Io.WillHear("make it", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["Step 1.", "Step 2.", "Step 3.", "Step 4."], drive.Io.Spoken);
        Assert.DoesNotContain("tone StillWorking", drive.Io.Script);
    }

    [Fact]
    public async Task NoticeWhileWaiting_IsSpokenOnTheCar()
    {
        await using var drive = new Drive(Feel).Start();
        await Wait.Until(() => drive.Io.WakeWaits >= 1 && drive.Session.State == DriveState.Waiting, "waiting");

        drive.Queue.Reply(VoiceReply.ForNotice("Your PDF is ready."));
        await drive.BackToWaiting();

        Assert.Equal(["car on", "say: Your PDF is ready.", "car off"], drive.Io.Script.Where(s => s != "wake"));
        Assert.Contains(drive.Events, e => e.Kind == DriveEventKind.Notice && e.Text == "Your PDF is ready.");
    }

    [Fact]
    public async Task NoticeDuringAnAnswer_IsSpokenAfterIt()
    {
        await using var drive = new Drive(Feel).Start();
        drive.Io.SpeakTime = TimeSpan.FromMilliseconds(60);
        drive.Queue.Respond = (request, queue) =>
        {
            queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
            if (request.Type != VoiceRequestTypes.Turn) return Task.CompletedTask;
            queue.Reply(request.TurnId, VoiceReplyTypes.Say, 1, "First part.");
            queue.Reply(VoiceReply.ForNotice("Your PDF is ready."));
            queue.Reply(request.TurnId, VoiceReplyTypes.Say, 2, "Second part.");
            queue.Reply(request.TurnId, VoiceReplyTypes.Done, 3);
            return Task.CompletedTask;
        };
        drive.Io.WillHear("tell me", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["First part.", "Second part.", "Your PDF is ready."], drive.Io.Spoken);
    }

    [Theory]
    [InlineData("what's the weather in Delhi", true)]
    [InlineData("aaj mausam kaisa hai", true)]
    [InlineData("what's the weather and", false)]

    [InlineData("Delhi ka mausam aur", false)]
    [InlineData("दिल्ली का मौसम और", false)]
    [InlineData("what is the", false)]
    [InlineData("weather", false)] // one word: probably more coming
    [InlineData("", false)]
    public void EndOfSpeech_ShortPauseOnlyWhenTheSentenceLooksFinished(string heard, bool quick) =>
        Assert.Equal(quick ? EndOfSpeech.Quick : EndOfSpeech.Full, EndOfSpeech.PauseAfter(heard));

    [Theory]
    [InlineData("send me the, um")]
    [InlineData("Okay Ab Aaj")] // 2026-12-17: sent mid-thought
    [InlineData("Accha")]
    [InlineData("so what do you think, okay")]
    public void EndOfSpeech_WaitsLongerAfterAnOpener(string heard) =>
        Assert.Equal(EndOfSpeech.Longer, EndOfSpeech.PauseAfter(heard));

    [Theory]
    [InlineData("aur kal ka weather", true)]
    [InlineData("Is Mamle mein RBI ki Kya guidance Hai", true)]
    [InlineData("G Bataye", true)]
    [InlineData("आज मौसम कैसा है", true)]
    [InlineData("Kya Aap mujhe ek Gulab Ke Phool ka SVG image Bana kar Bhej sakte hain", true)]
    [InlineData("Give me a poem about rose", false)]
    [InlineData("Which flower do I like the most", false)]
    [InlineData("So what do you recommend", false)]
    [InlineData("Okay so Noori likes to dig the ground when it's a sunny day", false)]
    [InlineData("Tell me a poem from kids", false)]
    public void HinglishDetection(string heard, bool hindi) => Assert.Equal(hindi, Hinglish.LooksHindi(heard));

    [Fact]
    public void EndOfSpeech_CanBeTurnedOff() =>
        Assert.Equal(EndOfSpeech.Full, EndOfSpeech.PauseAfter("what's the weather in Delhi", quickEnabled: false));

    [Fact]
    public void DevanagariDetection()
    {
        Assert.True(SpokenLines.HasDevanagari("ठीक है, done"));
        Assert.False(SpokenLines.HasDevanagari("theek hai"));
    }

    [Fact]
    public void NoticeReply_HasItsOwnTurnId()
    {
        var notice = VoiceReply.ForNotice("Your PDF is ready.");
        Assert.Equal(VoiceReplyTypes.Notice, notice.Type);
        Assert.StartsWith("notice-", notice.TurnId);
        Assert.Equal(0, notice.Seq);
        Assert.Equal("Your PDF is ready.", notice.Text);
    }
}
