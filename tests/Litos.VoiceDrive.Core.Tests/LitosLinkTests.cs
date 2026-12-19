using System.Collections.Concurrent;
using System.Threading.Channels;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>Live mode's ask_litos over the paired queues: what goes to the PC, and what the model gets back.</summary>
public sealed class LitosLinkTests
{
    [Fact]
    public async Task Ask_SendsAnAskInTheJourneysSession_AndJoinsWhatLitosSaid()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { });
        var answer = link.AskAsync("How much space is free on C?", CancellationToken.None);

        var request = await queue.NextRequestAsync();
        Assert.Equal(VoiceRequestTypes.Ask, request.Type);
        Assert.Equal("ask-journey-1234", request.SessionId);
        Assert.Equal("How much space is free on C?", request.Text);
        Assert.NotEqual(true, request.Background);

        queue.Reply(new VoiceReply(VoiceProtocol.Version, "say", "someone-else", 1, "a leftover from another turn"));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, request.TurnId, 2, "out of 476 GB."));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, request.TurnId, 1, "212 GB is free"));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, request.TurnId, 3, null));

        Assert.Equal("212 GB is free out of 476 GB.", await answer);
    }

    [Fact]
    public async Task Ask_WhenThePcDoesNotAcknowledge_SaysLitosIsNotAnswering()
    {
        var link = new LitosLink(new FakeQueue(), "phone-1", new JourneyLedger("journey-1234"), _ => { }) { AckTimeout = TimeSpan.FromMilliseconds(300) };
        var answer = await link.AskAsync("anything", CancellationToken.None);
        Assert.Contains("isn't answering", answer);
    }

    [Fact]
    public async Task Ask_PassesOnLitossError()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { });
        var answer = link.AskAsync("delete everything", CancellationToken.None);
        var request = await queue.NextRequestAsync();
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Error, request.TurnId, 1, "That needs your approval at the PC."));
        Assert.Equal("Litos couldn't do it: That needs your approval at the PC.", await answer);
    }

    [Fact]
    public async Task Ask_WhenLitosTakesTooLong_ReturnsWhatItHadSaid()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { }) { AnswerTimeout = TimeSpan.FromMilliseconds(500) };
        var answer = link.AskAsync("a long job", CancellationToken.None);
        var request = await queue.NextRequestAsync();
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, request.TurnId, 1, "Found 3 files so far."));
        Assert.Equal("Litos was still working; what it had said so far: Found 3 files so far.", await answer);
    }

    [Fact]
    public async Task Ask_WhenSendingFails_SaysItCouldNotReachThePc()
    {
        var link = new LitosLink(new FakeQueue { FailSend = true }, "phone-1", new JourneyLedger("journey-1234"), _ => { });
        Assert.Contains("couldn't be reached", await link.AskAsync("x", CancellationToken.None));
    }

    // ---------- what Litos remembers about the driver ----------

    [Fact]
    public async Task Profile_AsksInTheJourneysSession_AndReturnsWhatLitosRemembers()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { });
        var profile = link.GetProfileAsync(CancellationToken.None);

        var request = await queue.NextRequestAsync();
        Assert.Equal(VoiceRequestTypes.Profile, request.Type);
        Assert.Equal("ask-journey-1234", request.SessionId);
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, request.TurnId, 1, "Name: Nitin\nDaughter: Meera"));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, request.TurnId, 2, null));

        Assert.Equal("Name: Nitin\nDaughter: Meera", await profile.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Profile_WhenLitosRemembersNothing_IsNull()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { });
        var profile = link.GetProfileAsync(CancellationToken.None);
        var request = await queue.NextRequestAsync();
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, request.TurnId, 1, null));
        Assert.Null(await profile.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Profile_WhenThePcDoesNotAnswer_IsNull()
    {
        var link = new LitosLink(new FakeQueue(), "phone-1", new JourneyLedger("journey-1234"), _ => { }) { AckTimeout = TimeSpan.FromMilliseconds(300) };
        Assert.Null(await link.GetProfileAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Profile_WhileItWaits_AnAskStillGoesThrough_AndEachGetsItsOwnReplies()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { });
        var profile = link.GetProfileAsync(CancellationToken.None);
        var profileRequest = await queue.NextRequestAsync();
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, profileRequest.TurnId, 0, null));

        var answer = link.AskAsync("free space on C?", CancellationToken.None);
        var askRequest = await queue.NextRequestAsync(); // not held up behind the profile
        Assert.Equal(VoiceRequestTypes.Ask, askRequest.Type);

        // Both answers arrive mixed together while the ask is reading the queue.
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, askRequest.TurnId, 0, null));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, profileRequest.TurnId, 1, "Daughter: Meera"));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, askRequest.TurnId, 1, "212 GB free."));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, profileRequest.TurnId, 2, null));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, askRequest.TurnId, 2, null));

        Assert.Equal("212 GB free.", await answer.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Daughter: Meera", await profile.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // ---------- the conversation goes with every ask, and in checkpoints ----------

    [Fact]
    public async Task Ask_CarriesTheConversationThePcHasNotSaved_AndItsAckMarksItSaved()
    {
        var queue = new FakeQueue();
        var ledger = new JourneyLedger("journey-1234");
        ledger.Add("user", "Let's plan the Jaipur trip.");
        ledger.Add("assistant", "Amber Fort early, then Hawa Mahal.");
        var link = new LitosLink(queue, "phone-1", ledger, _ => { });

        var answer = link.AskAsync("Make a PDF summary and send it to my phone.", CancellationToken.None);
        var request = await queue.NextRequestAsync();
        Assert.Equal("journey-1234", request.Checkpoint!.JourneyId);
        Assert.Equal(["Let's plan the Jaipur trip.", "Amber Fort early, then Hawa Mahal."], request.Checkpoint.Turns.Select(t => t.Text));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, request.TurnId, 1, "Sending the PDF now."));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, request.TurnId, 2, null));
        await answer;

        Assert.False(ledger.HasUnsent);
        ledger.Add("user", "Thanks!");
        var next = link.AskAsync("anything else", CancellationToken.None);
        var second = await queue.NextRequestAsync();
        Assert.Equal(["Thanks!"], second.Checkpoint!.Turns.Select(t => t.Text)); // only what's new
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, second.TurnId, 1, null));
        await next;
    }

    [Fact]
    public async Task Ask_WithNoAck_KeepsTheConversationPending_ForTheNextTry()
    {
        var ledger = new JourneyLedger("journey-1234");
        ledger.Add("user", "Remember the hotel.");
        var link = new LitosLink(new FakeQueue(), "phone-1", ledger, _ => { }) { AckTimeout = TimeSpan.FromMilliseconds(200) };
        await link.AskAsync("x", CancellationToken.None);
        Assert.True(ledger.HasUnsent);
    }

    [Fact]
    public async Task Checkpoint_IsSent_AndMarkedSavedOnlyWhenAcked()
    {
        var queue = new FakeQueue();
        var ledger = new JourneyLedger("journey-1234");
        ledger.Add("user", "Hello");
        var link = new LitosLink(queue, "phone-1", ledger, _ => { });

        var saving = link.SendCheckpointAsync(CancellationToken.None);
        var request = await queue.NextRequestAsync();
        Assert.Equal(VoiceRequestTypes.Checkpoint, request.Type);
        Assert.Equal("ask-journey-1234", request.SessionId);
        Assert.True(ledger.HasUnsent);
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
        Assert.True(await saving);
        Assert.False(ledger.HasUnsent);
        Assert.True(await link.SendCheckpointAsync(CancellationToken.None)); // nothing to send
    }

    [Fact]
    public async Task Checkpoints_RunWhileDriving_AndOnceMoreWhenItStops()
    {
        var queue = new FakeQueue { AutoAck = true };
        var ledger = new JourneyLedger("journey-1234");
        var link = new LitosLink(queue, "phone-1", ledger, _ => { });
        using var stop = new CancellationTokenSource();
        var running = link.RunCheckpointsAsync(TimeSpan.FromMilliseconds(150), stop.Token);

        ledger.Add("user", "one");
        await Wait.Until(() => !ledger.HasUnsent, "saved while driving");
        ledger.Add("assistant", "two");
        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(ledger.HasUnsent); // the last lines went when it stopped
        Assert.Equal(2, queue.Sent.Count(r => r.Type == VoiceRequestTypes.Checkpoint));
    }

    // ---------- files and notices Litos sends on its own (send_to_phone, a background job finishing) ----------

    static VoiceFile Pdf() => new("f1", "india_biennale.pdf", 15_965_819, "application/pdf", "https://bucket/f1", DateTimeOffset.UtcNow.AddDays(7));

    [Fact]
    public async Task Inbox_BetweenRequests_PassesOnFilesAndNotices_AndDropsLeftovers()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { }) { InboxPoll = TimeSpan.FromMilliseconds(100) };
        var files = new ConcurrentQueue<VoiceFile>();
        var notices = new ConcurrentQueue<string>();
        link.FileArrived += files.Enqueue;
        link.NoticeArrived += notices.Enqueue;
        using var stop = new CancellationTokenSource();
        var running = link.RunInboxAsync(stop.Token);

        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, "an-old-turn", 1, "a leftover"));
        queue.Reply(VoiceReply.ForFile(Pdf()));
        queue.Reply(VoiceReply.ForNotice("Your India Biennale photo PDF is ready."));
        await Wait.Until(() => files.Count == 1 && notices.Count == 1, "file and notice passed on");
        Assert.Equal("india_biennale.pdf", Assert.Single(files).Name);
        Assert.Equal("Your India Biennale photo PDF is ready.", Assert.Single(notices));

        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Ask_AFileArrivingMeanwhile_IsPassedOn_NotDropped()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { });
        VoiceFile? got = null;
        link.FileArrived += f => got = f;
        var answer = link.AskAsync("make the PDF", CancellationToken.None);
        var request = await queue.NextRequestAsync();

        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
        queue.Reply(VoiceReply.ForFile(Pdf()));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, request.TurnId, 1, "Sent it."));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, request.TurnId, 2, null));

        Assert.Equal("Sent it.", await answer);
        Assert.Equal("f1", got?.FileId);
    }

    [Fact]
    public async Task Inbox_WhileItRuns_AnAskStillGoesThrough()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { }) { InboxPoll = TimeSpan.FromMilliseconds(200) };
        using var stop = new CancellationTokenSource();
        var running = link.RunInboxAsync(stop.Token);
        await Task.Delay(100); // the inbox is mid-read

        var answer = link.AskAsync("anything", CancellationToken.None);
        var request = await queue.NextRequestAsync();
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, request.TurnId, 1, "Done."));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, request.TurnId, 2, null));
        Assert.Equal("Done.", await answer.WaitAsync(TimeSpan.FromSeconds(5)));

        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task UploadLinks_ArePassedOn_WhileSomethingElseIsAsked()
    {
        var queue = new FakeQueue();
        var link = new LitosLink(queue, "phone-1", new JourneyLedger("journey-1234"), _ => { });
        var uploads = new ConcurrentQueue<VoiceUpload>();
        link.UploadArrived += uploads.Enqueue;
        var answer = link.AskAsync("anything", CancellationToken.None);
        var request = await queue.NextRequestAsync();

        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Upload, "share-turn", 0, null, Upload: new VoiceUpload("f1", "put", "get", DateTimeOffset.UtcNow)));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Say, request.TurnId, 1, "Done."));
        queue.Reply(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, request.TurnId, 2, null));

        Assert.Equal("Done.", await answer);
        Assert.Equal("f1", Assert.Single(uploads).FileId);
    }

    [Fact]
    public async Task Ping_DuringADrive_GivesTheRoundTrip_OrNullWithoutAnAnswer()
    {
        var link = new LitosLink(new FakeQueue { AutoAck = true }, "phone-1", new JourneyLedger("journey-1234"), _ => { });
        Assert.NotNull(await link.PingAsync(CancellationToken.None));
        var silent = new LitosLink(new FakeQueue(), "phone-1", new JourneyLedger("journey-1234"), _ => { }) { AckTimeout = TimeSpan.FromMilliseconds(200) };
        Assert.Null(await silent.PingAsync(CancellationToken.None));
    }

    sealed class FakeQueue : IPhoneQueue
    {
        readonly Channel<VoiceRequest> _requests = Channel.CreateUnbounded<VoiceRequest>();
        readonly ConcurrentQueue<VoiceReply> _replies = new();
        public bool FailSend, AutoAck;
        public ConcurrentQueue<VoiceRequest> Sent { get; } = new();

        public Task<VoiceRequest> NextRequestAsync() => _requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        public void Reply(VoiceReply reply) => _replies.Enqueue(reply);

        public Task SendAsync(VoiceRequest request, CancellationToken ct)
        {
            if (FailSend) throw new HttpRequestException("no network");
            Sent.Enqueue(request);
            if (AutoAck) _replies.Enqueue(new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null));
            else _requests.Writer.TryWrite(request);
            return Task.CompletedTask;
        }

        public async Task<IReadOnlyList<VoiceReply>> ReceiveAsync(CancellationToken ct)
        {
            // Like a long poll: returns as soon as something has arrived, or keeps waiting until cancelled.
            while (_replies.IsEmpty) await Task.Delay(20, ct);
            var batch = new List<VoiceReply>();
            while (_replies.TryDequeue(out var r)) batch.Add(r);
            return batch;
        }
    }
}
