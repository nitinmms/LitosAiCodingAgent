using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.WakeWord;

namespace Litos.VoiceDrive.Core.Tests;

public sealed class PhonePairingTests
{
    const string Requests = "https://sqs.us-east-1.amazonaws.com/123456789012/litos-voice-requests.fifo";
    const string Replies = "https://sqs.us-east-1.amazonaws.com/123456789012/litos-voice-replies.fifo";
    static readonly DateTimeOffset Now = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    static string Code(int v = 1, string requests = Requests, string replies = Replies, string device = "phone-1",
        string? keyId = "AKIAEXAMPLEKEY1234", string? secret = "secret") =>
        VoiceProtocol.Serialize(new VoicePairingPayload(v, requests, replies, device, keyId, secret));

    [Fact]
    public void ValidCode_GivesThePairing()
    {
        var pairing = PhonePairing.FromQrText(Code(), Now, out var problem);

        Assert.Null(problem);
        Assert.NotNull(pairing);
        Assert.Equal(Requests, pairing.RequestQueueUrl);
        Assert.Equal(Replies, pairing.ReplyQueueUrl);
        Assert.Equal("phone-1", pairing.DeviceId);
        Assert.Equal("us-east-1", pairing.Region);
        Assert.Equal(Now, pairing.PairedAt);
        Assert.Equal("**************1234", pairing.MaskedKeyId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com/some-other-qr")]
    [InlineData("{\"hello\":1}")]
    public void SomeOtherQrCode_IsRefused(string? text)
    {
        Assert.Null(PhonePairing.FromQrText(text, Now, out var problem));
        Assert.Contains("isn't a Litos pairing code", problem);
    }

    [Fact]
    public void OtherProtocolVersion_IsRefused()
    {
        Assert.Null(PhonePairing.FromQrText(Code(v: 2), Now, out var problem));
        Assert.Contains("different version", problem);
    }

    [Fact]
    public void QueuesInDifferentRegions_AreRefused()
    {
        Assert.Null(PhonePairing.FromQrText(Code(replies: Replies.Replace("us-east-1", "eu-west-1")), Now, out var problem));
        Assert.Contains("different AWS regions", problem);
    }

    [Fact]
    public void NonSqsUrl_IsRefused()
    {
        Assert.Null(PhonePairing.FromQrText(Code(requests: "https://example.com/queue"), Now, out var problem));
        Assert.Contains("aren't Amazon SQS queue URLs", problem);
    }

    [Theory]
    [InlineData(null, "secret")]
    [InlineData("AKIA1", null)]
    [InlineData(" ", "secret")]
    public void CodeWithoutThePhonesKey_IsRefused(string? keyId, string? secret)
    {
        Assert.Null(PhonePairing.FromQrText(Code(keyId: keyId, secret: secret), Now, out var problem));
        Assert.Contains("no AWS key for the phone", problem);
    }
}

public sealed class WakeWordDetectorTests
{
    static WakeWordDetector Detector()
    {
        var models = Path.Combine(AppContext.BaseDirectory, "Models");
        return new WakeWordDetector(
            File.ReadAllBytes(Path.Combine(models, "melspectrogram.onnx")),
            File.ReadAllBytes(Path.Combine(models, "embedding_model.onnx")),
            File.ReadAllBytes(Path.Combine(models, "hey_jarvis_v0.1.onnx")),
            seed: 1);
    }

    /// <summary>2 s of silence, the clip, 1 s of silence, scored chunk by chunk.</summary>
    static List<float> Scores(WakeWordDetector detector, string clip)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Audio", clip));
        var speech = new short[(bytes.Length - 44) / 2];
        Buffer.BlockCopy(bytes, 44, speech, 0, speech.Length * 2);
        var audio = new short[32000].Concat(speech).Concat(new short[16000]).ToArray();
        var scores = new List<float>();
        for (var i = 0; i + WakeWordDetector.ChunkSamples <= audio.Length; i += WakeWordDetector.ChunkSamples)
            scores.Add(detector.Process(audio.AsSpan(i, WakeWordDetector.ChunkSamples)));
        return scores;
    }

    // Python openwakeword 0.6.0 gives a peak of 0.998 at chunk 38 for this clip and 0.000 for the other (2026-12-15).
    [Fact]
    public void HeyJarvis_Fires_LikeThePythonOriginal()
    {
        using var detector = Detector();

        var scores = Scores(detector, "hey-jarvis.wav");

        Assert.True(scores.Max() > 0.95f, $"peak {scores.Max():0.000}");
        Assert.Equal(38, scores.IndexOf(scores.Max()));
        Assert.All(scores.Take(30), s => Assert.True(s < 0.05f));
    }

    [Fact]
    public void OrdinarySentence_DoesNotFire()
    {
        using var detector = Detector();

        Assert.True(Scores(detector, "turn-left.wav").Max() < 0.05f);
    }

    [Fact]
    public void Reset_ForgetsTheWakeWord()
    {
        using var detector = Detector();
        Scores(detector, "hey-jarvis.wav");

        detector.Reset(1);
        var silence = new short[WakeWordDetector.ChunkSamples];

        Assert.Equal(0f, detector.Process(silence)); // warm-up predictions are zero
    }

    [Fact]
    public void WrongChunkSize_IsRefused()
    {
        using var detector = Detector();

        Assert.Throws<ArgumentException>(() => detector.Process(new short[100]));
    }
}

public sealed class LinkCheckTests
{
    [Fact]
    public async Task Ack_GivesTheRoundTrip_AndLeftoversAreSkipped()
    {
        var queue = new FakePhoneQueue();
        queue.Respond = (request, q) =>
        {
            q.Reply("leftover-from-a-drive", Litos.VoiceDrive.Contracts.VoiceReplyTypes.Say, 3, "old");
            q.Reply(request.TurnId, Litos.VoiceDrive.Contracts.VoiceReplyTypes.Ack, 0);
            return Task.CompletedTask;
        };

        var latency = await LinkCheck.PingAsync(queue, "phone-1", TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.NotNull(latency);
        var ping = Assert.Single(queue.Sent);
        Assert.Equal(Litos.VoiceDrive.Contracts.VoiceRequestTypes.Ping, ping.Type);
        Assert.StartsWith("check-", ping.SessionId);
    }

    [Fact]
    public async Task NoAck_GivesNull()
    {
        var queue = new FakePhoneQueue { Respond = (_, _) => Task.CompletedTask };

        Assert.Null(await LinkCheck.PingAsync(queue, "phone-1", TimeSpan.FromMilliseconds(150), CancellationToken.None));
    }
}
