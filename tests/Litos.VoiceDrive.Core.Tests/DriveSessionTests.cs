using System.Collections.Concurrent;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Drive;

namespace Litos.VoiceDrive.Core.Tests;

public sealed partial class DriveSessionTests
{
    /// <summary>The §5 timing rules shrunk to milliseconds; the proportions are kept.</summary>
    static readonly DriveSettings Fast = new()
    {
        AfterWakeWordStart = TimeSpan.FromMilliseconds(30),
        ListenStart = TimeSpan.FromMilliseconds(30),
        FollowUpWindow = TimeSpan.FromMilliseconds(30),
        SendAttempt = TimeSpan.FromMilliseconds(300),
        SendRetryDelay = TimeSpan.FromMilliseconds(10),
        SendGiveUp = TimeSpan.FromMilliseconds(200),
        AckSoft = TimeSpan.FromMilliseconds(150),
        AckHard = TimeSpan.FromMilliseconds(400),
        StillWorkingEvery = TimeSpan.FromMilliseconds(80),
        GiveUpAfter = TimeSpan.FromMilliseconds(500),
        PingTimeout = TimeSpan.FromMilliseconds(200),
        PollRetryDelay = TimeSpan.FromMilliseconds(10),
    };

    sealed class Drive : IAsyncDisposable
    {
        readonly CancellationTokenSource _stop = new();
        public FakePhoneQueue Queue { get; } = new();
        public FakeVoiceIo Io { get; } = new();
        public DriveSession Session { get; }
        public ConcurrentQueue<DriveEvent> Events { get; } = new();
        public ConcurrentQueue<VoiceFile> Files { get; } = new();
        public Task Run { get; private set; } = Task.CompletedTask;

        public Drive(DriveSettings? settings = null)
        {
            Session = new DriveSession(Queue, Io, settings ?? Fast, "phone-1", onFile: Files.Enqueue);
            Session.Changed += Events.Enqueue;
        }

        public Drive Start()
        {
            Run = Task.Run(() => Session.RunAsync(_stop.Token));
            return this;
        }

        /// <summary>Waits until a whole exchange is over: car audio released and waiting for the wake word again.</summary>
        public Task BackToWaiting(int wakeWaits = 2) =>
            Wait.Until(() => Io.WakeWaits >= wakeWaits && Session.State == DriveState.Waiting && !Io.CarOn, "back to waiting");

        public void Stop() => _stop.Cancel();

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await Run;
        }
    }

    static Func<VoiceRequest, FakePhoneQueue, Task> Answer(params (string Type, string? Text)[] replies) => (request, queue) =>
    {
        queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
        if (request.Type != VoiceRequestTypes.Turn) return Task.CompletedTask;
        var seq = 1;
        foreach (var (type, text) in replies) queue.Reply(request.TurnId, type, seq++, text);
        return Task.CompletedTask;
    };

    [Fact]
    public async Task QuestionInOneBreathWithTheWakeWord_IsSent_AndTheAnswerIsSpokenOnTheCar()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "March came to two thousand six hundred."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("what was the March total", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["what was the March total"], drive.Queue.Turns.Select(t => t.Text));
        Assert.Equal(
        [
            "wake",
            "listen PhoneAfterWakeWord: what was the March total",
            "car on",
            "tone Thinking",
            "say: March came to two thousand six hundred.",
            "listen Car: (silence)",
            "car off",
        ], drive.Io.Script);
        var turn = drive.Queue.Turns.Single();
        Assert.Equal(drive.Session.SessionId, turn.SessionId);
        Assert.Equal("phone-1", turn.DeviceId);
    }

    [Fact]
    public async Task WakeWordAlone_AsksYes_ThenListensOnTheCar()
    {
        await using var drive = new Drive().Start();
        drive.Io.WillHear(null, "what time is it", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["what time is it"], drive.Queue.Turns.Select(t => t.Text));
        var script = drive.Io.Script.ToList();
        Assert.True(script.IndexOf("say: Yes?") < script.IndexOf("listen Car: what time is it"));
        Assert.True(script.IndexOf("car on") < script.IndexOf("say: Yes?"));
    }

    [Fact]
    public async Task WakeWordSaidAgainAsAFollowUp_GetsYes_AndIsNotSentToLitos()
    {
        // 2026-12-16: the app was already listening and heard just "hey Jarvis"; Litos took 15 s to say "I'm here".
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Sure."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("first question", "hey Jarvis", "give me some tips on running the 400 m", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["first question", "give me some tips on running the 400 m"], drive.Queue.Turns.Select(t => t.Text));
        var script = drive.Io.Script.ToList();
        Assert.True(script.IndexOf("listen Car: hey Jarvis") < script.IndexOf("say: Yes?"));
        Assert.True(script.IndexOf("say: Yes?") < script.IndexOf("listen Car: give me some tips on running the 400 m"));
    }

    [Fact]
    public async Task WakeWordTwiceInARow_StopsAfterTheSecondYes()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Sure."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("first question", "hey Jarvis", "Hey Jarvis.");

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["first question"], drive.Queue.Turns.Select(t => t.Text));
        Assert.Equal(["Sure.", SpokenLines.Yes], drive.Io.Spoken);
    }

    [Fact]
    public async Task WakePhraseRepeatedWithTheQuestion_IsLeftOut()
    {
        await using var drive = new Drive().Start();
        drive.Io.WillHear("hey Jarvis what time is it", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["what time is it"], drive.Queue.Turns.Select(t => t.Text));
    }

    [Fact]
    public async Task OnlyTheWakePhraseAfterTheWakeWord_AsksYes()
    {
        await using var drive = new Drive().Start();
        drive.Io.WillHear("hey Jarvis", "what time is it", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["what time is it"], drive.Queue.Turns.Select(t => t.Text));
        Assert.Contains("say: Yes?", drive.Io.Script);
    }

    [Theory]
    [InlineData("hey Jarvis", "")]
    [InlineData("Hey Jarvis.", "")]
    [InlineData("hey jarvis, what's the weather", "what's the weather")]
    [InlineData("OK Jarvis play the news", "play the news")]
    [InlineData("a Jarvis kya haal hai", "kya haal hai")]
    [InlineData("hey javis", "")]
    [InlineData("Jarvis", "")]
    [InlineData("what does Jarvis mean in Iron Man", "what does Jarvis mean in Iron Man")] // only at the start
    [InlineData("hey can you help me", "hey can you help me")]
    [InlineData("Jarvisburg in North Carolina", "Jarvisburg in North Carolina")]
    public void WakePhrase_IsDroppedOnlyFromTheStart(string heard, string question) => Assert.Equal(question, WakePhrase.Strip(heard));

    [Fact]
    public async Task NothingSaidAfterYes_SaysDidNotCatch_AndSendsNothing()
    {
        await using var drive = new Drive().Start();
        drive.Io.WillHear(null, null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.Yes, SpokenLines.DidNotCatch], drive.Io.Spoken);
        Assert.Empty(drive.Queue.Turns);
    }

    [Fact]
    public async Task FollowUp_NeedsNoWakeWord_AndStaysInTheSameSession()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Sure."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("first question", "and a follow-up", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        var turns = drive.Queue.Turns.ToList();
        Assert.Equal(["first question", "and a follow-up"], turns.Select(t => t.Text));
        Assert.Single(turns.Select(t => t.SessionId).Distinct());
        Assert.NotEqual(turns[0].TurnId, turns[1].TurnId);
        Assert.Equal(1, drive.Io.Script.Count(s => s == "wake"));
        Assert.Equal(1, drive.Io.Script.Count(s => s == "car on"));
    }

    [Fact]
    public async Task FollowUpsTurnedOff_GoStraightBackToWaiting()
    {
        await using var drive = new Drive(Fast with { FollowUpWindow = TimeSpan.Zero }).Start();
        drive.Io.WillHear("one question");

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.DoesNotContain(drive.Io.Script, s => s.StartsWith("listen Car"));
    }

    [Fact]
    public async Task LateAck_SaysStillTrying_ThenCarriesOn()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = async (request, queue) =>
        {
            if (request.Type == VoiceRequestTypes.Turn) await Task.Delay(250); // between the soft (150) and hard (400) limits
            await Answer((VoiceReplyTypes.Say, "Done it."), (VoiceReplyTypes.Done, null))(request, queue);
        };
        drive.Io.WillHear("do the thing", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.StillTrying, "Done it."], drive.Io.Spoken);
    }

    [Fact]
    public async Task NoAck_SaysNotAnswering_AndDoesNotListenForFollowUps()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = (request, queue) =>
        {
            if (request.Type == VoiceRequestTypes.Ping) queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
            return Task.CompletedTask;
        };
        drive.Io.WillHear("anyone home");

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.StillTrying, SpokenLines.NotAnswering], drive.Io.Spoken);
        Assert.DoesNotContain(drive.Io.Script, s => s.StartsWith("listen Car"));
        Assert.Contains(drive.Events, e => e.Kind == DriveEventKind.Notice && e.Text == SpokenLines.NotAnswering);
    }

    [Fact]
    public async Task SendFails_WarnsOnce_AndRetriesWithTheSameTurnId()
    {
        await using var drive = new Drive();
        drive.Queue.FailingAttempts.UnionWith([2, 3]); // attempt 1 is the drive's opening ping
        drive.Start();
        await Wait.Until(() => drive.Queue.Attempts >= 1, "the ping went out");
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Got it."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("send this", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.SignalTrouble, "Got it."], drive.Io.Spoken);
        var turnAttempts = drive.Queue.Attempted.Where(r => r.Type == VoiceRequestTypes.Turn).ToList();
        Assert.Equal(3, turnAttempts.Count);
        Assert.Single(turnAttempts.Select(r => r.DeduplicationId).Distinct());
        Assert.Single(drive.Queue.Turns);
    }

    [Fact]
    public async Task SendNeverSucceeds_GivesUpAndSaysSo()
    {
        await using var drive = new Drive();
        drive.Queue.FailingAttempts.UnionWith(Enumerable.Range(2, 500));
        drive.Start();
        await Wait.Until(() => drive.Queue.Attempts >= 1, "the ping went out");
        drive.Io.WillHear("send this");

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal([SpokenLines.SignalTrouble, SpokenLines.CouldNotSend], drive.Io.Spoken);
        Assert.Empty(drive.Queue.Turns);
    }

    [Fact]
    public async Task RepliesForOtherTurns_AndRepeatedReplies_AreNotSpoken()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = (request, queue) =>
        {
            queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
            if (request.Type != VoiceRequestTypes.Turn) return Task.CompletedTask;
            queue.Reply("an-old-turn", VoiceReplyTypes.Say, 5, "Stale answer.");
            queue.Reply(request.TurnId, VoiceReplyTypes.Say, 1, "Fresh answer.");
            queue.Reply(request.TurnId, VoiceReplyTypes.Say, 1, "Fresh answer.");
            queue.Reply(request.TurnId, VoiceReplyTypes.Done, 2);
            return Task.CompletedTask;
        };
        drive.Io.WillHear("question", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["Fresh answer."], drive.Io.Spoken);
    }

    [Fact]
    public async Task ToolLines_AreSpokenInOrderWithTheAnswer()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Tool, "Let me work that out."), (VoiceReplyTypes.Say, "About a thousand."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("average for South", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["Let me work that out.", "About a thousand."], drive.Io.Spoken);
        Assert.Contains(drive.Events, e => e.Kind == DriveEventKind.Tool && e.Text == "Let me work that out.");
        Assert.Contains(drive.Events, e => e.Kind == DriveEventKind.Litos && e.Text == "About a thousand.");
    }

    [Fact]
    public async Task QuietPc_PlaysTheStillWorkingTone()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = async (request, queue) =>
        {
            queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
            if (request.Type != VoiceRequestTypes.Turn) return;
            await Task.Delay(220); // StillWorkingEvery is 80
            queue.Reply(request.TurnId, VoiceReplyTypes.Say, 1, "Finally.");
            queue.Reply(request.TurnId, VoiceReplyTypes.Done, 2);
        };
        drive.Io.WillHear("slow job", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        var script = drive.Io.Script.ToList();
        Assert.Contains("tone StillWorking", script);
        Assert.True(script.IndexOf("tone StillWorking") < script.IndexOf("say: Finally."));
    }

    [Fact]
    public async Task VeryLongTurn_StopsWaitingAfterTheLimit()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer(); // ack, then nothing
        drive.Io.WillHear("huge job");

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        // Quiet gaps along the way: a tone, then a spoken "still on it", taking turns (ReadMe_VoiceDriveConversation §5.1).
        var spoken = drive.Io.Spoken.ToList();
        Assert.Equal(SpokenLines.TakingAWhile, spoken[^1]);
        Assert.NotEmpty(spoken[..^1]);
        Assert.All(spoken[..^1], line => Assert.Contains(line, SpokenLines.StillOnIt));
        Assert.DoesNotContain(drive.Io.Script, s => s.StartsWith("listen Car"));
    }

    [Fact]
    public async Task ErrorReply_IsSpoken_AndFollowUpsStillWork()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = Answer((VoiceReplyTypes.Error, "Sorry, something went wrong on the computer."));
        drive.Io.WillHear("break it", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["Sorry, something went wrong on the computer."], drive.Io.Spoken);
        Assert.Contains("listen Car: (silence)", drive.Io.Script);
    }

    [Fact]
    public async Task ButtonWhileSpeaking_CutsOff_CancelsOnThePc_AndListens()
    {
        await using var drive = new Drive().Start();
        drive.Io.SpeakTime = TimeSpan.FromMilliseconds(400);
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "A very long answer."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("first question", "something else", null);

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Io.Spoken.Contains("A very long answer."), "the answer starts");
        drive.Session.Press();
        await drive.BackToWaiting();

        var script = drive.Io.Script.ToList();
        Assert.Equal("speech cut off", script[script.IndexOf("say: A very long answer.") + 1]);
        var turns = drive.Queue.Turns.ToList();
        Assert.Equal(["first question", "something else"], turns.Select(t => t.Text));
        var cancel = Assert.Single(drive.Queue.Sent, r => r.Type == VoiceRequestTypes.Cancel);
        Assert.Equal(turns[0].TurnId, cancel.TurnId);
        Assert.Contains("listen Car: something else", script);
    }

    [Fact]
    public async Task CallWhileSpeaking_CutsOff_CancelsOnThePc_ReleasesTheCar_AndListensForNothingUntilItEnds()
    {
        await using var drive = new Drive().Start();
        drive.Io.SpeakTime = TimeSpan.FromMilliseconds(400);
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "A very long answer."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("first question");

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Io.Spoken.Contains("A very long answer."), "the answer starts");
        drive.Session.CallStarted();
        await Wait.Until(() => drive.Events.Any(e => e.Kind == DriveEventKind.Notice && e.Text == SpokenLines.PausedForCall), "paused");

        Assert.True(drive.Session.OnCall);
        Assert.False(drive.Io.CarOn);
        var script = drive.Io.Script.ToList();
        Assert.Equal("speech cut off", script[script.IndexOf("say: A very long answer.") + 1]);
        Assert.Equal("car off", script[^1]);
        var cancel = Assert.Single(drive.Queue.Sent, r => r.Type == VoiceRequestTypes.Cancel);
        Assert.Equal(drive.Queue.Turns.Single().TurnId, cancel.TurnId);
        Assert.DoesNotContain(SpokenLines.PausedForCall, drive.Io.Spoken); // shown and logged, never spoken

        await Task.Delay(150); // a whole follow-up window and more: still nothing listening
        Assert.Equal(1, drive.Io.WakeWaits);
        Assert.Equal(script.Count, drive.Io.Script.Count);

        drive.Session.CallEnded();
        await Wait.Until(() => drive.Io.WakeWaits >= 2, "waiting for the wake word again");
        Assert.False(drive.Session.OnCall);
    }

    [Fact]
    public async Task CallWhileWaiting_StopsTheWakeWord_IgnoresTheButton_AndCarriesOnAfterwards()
    {
        await using var drive = new Drive().Start();
        await Wait.Until(() => drive.Io.WakeWaits >= 1 && drive.Session.State == DriveState.Waiting, "waiting");

        drive.Session.CallStarted();
        drive.Session.CallStarted(); // ringing, then answered: one call
        drive.Session.Press();
        await Task.Delay(150);

        Assert.Equal(1, drive.Io.WakeWaits);
        Assert.Empty(drive.Io.Spoken);
        Assert.False(drive.Io.CarOn);

        drive.Session.CallEnded();
        drive.Session.CallEnded();
        await Wait.Until(() => drive.Io.WakeWaits >= 2, "waiting for the wake word again");
        await Task.Delay(50);
        Assert.Empty(drive.Io.Spoken); // the button pressed during the call doesn't fire afterwards

        drive.Io.WillHear("after the call", null);
        drive.Io.SayWakeWord();
        await drive.BackToWaiting(wakeWaits: 3);
        Assert.Equal(["after the call"], drive.Queue.Turns.Select(t => t.Text));
        Assert.DoesNotContain(drive.Queue.Sent, r => r.Type == VoiceRequestTypes.Cancel);
    }

    [Fact]
    public async Task CallEnded_WithoutACall_ChangesNothing()
    {
        await using var drive = new Drive().Start();
        drive.Io.WillHear("hello", null);
        await Wait.Until(() => drive.Io.WakeWaits >= 1, "waiting");

        drive.Session.CallEnded();
        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["hello"], drive.Queue.Turns.Select(t => t.Text));
        Assert.DoesNotContain(drive.Events, e => e.Text == SpokenLines.PausedForCall);
    }

    static VoiceFile File(string name) =>
        new("f-" + name, name, 100, "application/pdf", "https://example/x", DateTimeOffset.UtcNow.AddDays(7));

    [Fact]
    public async Task FileReply_IsHandedOver_EvenWithNoTurnWaitingForIt()
    {
        await using var drive = new Drive().Start();
        await Wait.Until(() => drive.Session.State == DriveState.Waiting, "waiting");

        drive.Queue.Reply(VoiceReply.ForFile(File("strategy.pdf")));
        await Wait.Until(() => !drive.Files.IsEmpty, "the file handed over");

        Assert.Equal("strategy.pdf", Assert.Single(drive.Files).Name);
        Assert.Empty(drive.Io.Spoken); // the receiver announces once it's saved, not the session
    }

    [Fact]
    public async Task FileReply_DuringAnAnswer_DoesNotDisturbTheTurn()
    {
        await using var drive = new Drive().Start();
        drive.Queue.Respond = (request, queue) =>
        {
            queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
            if (request.Type != VoiceRequestTypes.Turn) return Task.CompletedTask;
            queue.Reply(request.TurnId, VoiceReplyTypes.Say, 1, "I'll make the PDF now.");
            queue.Reply(VoiceReply.ForFile(File("strategy.pdf")));
            queue.Reply(request.TurnId, VoiceReplyTypes.Say, 2, "It's on its way.");
            queue.Reply(request.TurnId, VoiceReplyTypes.Done, 3);
            return Task.CompletedTask;
        };
        drive.Io.WillHear("make me a pdf", null);

        drive.Io.SayWakeWord();
        await drive.BackToWaiting();

        Assert.Equal(["I'll make the PDF now.", "It's on its way."], drive.Io.Spoken);
        Assert.Single(drive.Files);
    }

    [Fact]
    public async Task AnnouncementWhileWaiting_IsSpokenOnTheCar_ThenBackToWaiting()
    {
        await using var drive = new Drive().Start();
        await Wait.Until(() => drive.Io.WakeWaits >= 1 && drive.Session.State == DriveState.Waiting, "waiting");

        drive.Session.Announce("I've saved the PDF strategy to your phone.");
        await drive.BackToWaiting();

        Assert.Equal(["car on", "say: I've saved the PDF strategy to your phone.", "car off"], drive.Io.Script.Where(s => s != "wake"));
        Assert.Empty(drive.Queue.Turns);
    }

    [Fact]
    public async Task AnnouncementDuringAnAnswer_WaitsForTheAnswerToFinish()
    {
        await using var drive = new Drive().Start();
        drive.Io.SpeakTime = TimeSpan.FromMilliseconds(100);
        drive.Queue.Respond = Answer((VoiceReplyTypes.Say, "Here is the answer."), (VoiceReplyTypes.Done, null));
        drive.Io.WillHear("question", null);

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Io.Spoken.Contains("Here is the answer."), "the answer starts");
        drive.Session.Announce("I've saved the file to your phone.");
        await drive.BackToWaiting();

        var script = drive.Io.Script.ToList();
        var answer = script.IndexOf("say: Here is the answer.");
        Assert.Equal("say: I've saved the file to your phone.", script[answer + 1]);
        Assert.Equal("listen Car: (silence)", script[answer + 2]); // then the follow-up window as usual
        Assert.Equal(1, drive.Io.Spoken.Count(s => s.Contains("saved")));
    }

    [Fact]
    public async Task AnnouncementDuringACall_WaitsUntilTheCallEnds()
    {
        await using var drive = new Drive().Start();
        await Wait.Until(() => drive.Io.WakeWaits >= 1, "waiting");
        drive.Session.CallStarted();
        await Task.Delay(30);

        drive.Session.Announce("I've saved the file to your phone.");
        await Task.Delay(100);
        Assert.Empty(drive.Io.Spoken);

        drive.Session.CallEnded();
        await Wait.Until(() => drive.Io.Spoken.Any(), "spoken after the call");
        await drive.BackToWaiting();
        Assert.Equal(["I've saved the file to your phone."], drive.Io.Spoken);
    }

    [Theory]
    [InlineData("tic-tac-toe-strategy.pdf", "I've saved the PDF tic tac toe strategy to your phone.")]
    [InlineData("march_sales.xlsx", "I've saved the spreadsheet march sales to your phone.")]
    [InlineData("photo.jpg", "I've saved the picture photo to your phone.")]
    [InlineData("archive.zip", "I've saved the file archive to your phone.")]
    public void FileSavedLine(string name, string expected) => Assert.Equal(expected, SpokenLines.FileSaved(name));

    [Fact]
    public async Task ButtonWhileWaiting_StartsAConversation_WithYes()
    {
        await using var drive = new Drive().Start();
        drive.Io.WillHear("what's next", null);
        await Wait.Until(() => drive.Session.State == DriveState.Waiting, "waiting");

        drive.Session.Press();
        await drive.BackToWaiting();

        Assert.Equal(["what's next"], drive.Queue.Turns.Select(t => t.Text));
        Assert.DoesNotContain(drive.Io.Script, s => s.StartsWith("listen PhoneAfterWakeWord"));
        Assert.Equal("say: Yes?", drive.Io.Script.First(s => s.StartsWith("say:")));
    }

    [Fact]
    public async Task OpeningPing_ReportsThePcOnline()
    {
        await using var drive = new Drive().Start();

        await Wait.Until(() => drive.Events.Any(e => e.Kind == DriveEventKind.PcOnline), "PC online");

        var online = drive.Events.First(e => e.Kind == DriveEventKind.PcOnline);
        Assert.NotNull(online.Latency);
        Assert.Equal(VoiceRequestTypes.Ping, drive.Queue.Sent[0].Type);
    }

    [Fact]
    public async Task OpeningPing_WithNoAck_ReportsThePcOffline()
    {
        await using var drive = new Drive();
        drive.Queue.Respond = (_, _) => Task.CompletedTask;
        drive.Start();

        await Wait.Until(() => drive.Events.Any(e => e.Kind == DriveEventKind.PcOffline), "PC offline");
    }

    [Fact]
    public async Task WakeWordEngineFailure_DoesNotEndTheDrive()
    {
        await using var drive = new Drive();
        drive.Io.WakeFailure = new InvalidOperationException("microphone busy");
        drive.Start();
        drive.Io.WillHear("still there?", null);

        await Wait.Until(() => drive.Io.WakeWaits >= 2, "waiting again after the failure");
        drive.Io.SayWakeWord();
        await drive.BackToWaiting(wakeWaits: 3);

        Assert.Equal(["still there?"], drive.Queue.Turns.Select(t => t.Text));
    }

    [Fact]
    public async Task StoppingMidTurn_EndsTheDrive_AndReleasesTheCar()
    {
        var drive = new Drive().Start();
        drive.Queue.Respond = Answer(); // never finishes
        drive.Io.WillHear("long job");
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Session.State == DriveState.Working, "working");

        drive.Stop();
        await drive.Run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DriveState.Stopped, drive.Session.State);
        Assert.False(drive.Io.CarOn);
        await drive.DisposeAsync();
    }
}
