using System.Diagnostics;
using Amazon;
using Amazon.SQS;
using Amazon.SQS.Model;
using Litos.VoiceDrive.Contracts;

// Console stand-in for the Voice Drive phone app (docs/ReadMe_VoiceDrive.md §9).
//
//   litos-voice --profile litos-phone --requests <url> --replies <url> --device <id> [--say "question"] [--timeout 180]
//   litos-voice --s2s [--wav a.wav …]   (speech-to-speech car check against OpenRouter's realtime Fish model; see S2sMode.cs)
//   litos-voice --drive --profile … --requests … --replies … --device …   (the phone app's own conversation flow; see DriveMode.cs)
//
// The key comes only from the named profile, never the ambient AWS_* variables: a PC that already
// has a broader AWS key in its environment must not be used to test the narrow phone key.
//
// Interactive: type a line to send it as a turn; /ping, /cancel, /quit. With --say it sends one
// turn, prints the replies, and exits 0 on "done" (1 on timeout or no ack), for scripted checks.

if (args.Contains("--s2s")) return await S2sMode.RunAsync(args); // speech-to-speech car check; see S2sMode.cs

var options = ParseArgs(args);
if (options is null)
{
    Console.Error.WriteLine("Usage: litos-voice --profile <aws-profile> --requests <url> --replies <url> --device <id> [--say \"text\"] [--timeout <seconds>]");
    return 2;
}

var region = VoiceProtocol.RegionFromQueueUrl(options.RequestsUrl);
if (region is null || VoiceProtocol.RegionFromQueueUrl(options.RepliesUrl) is null)
{
    Console.Error.WriteLine("Both URLs must be SQS queue URLs: https://sqs.<region>.amazonaws.com/<account>/<name>.fifo");
    return 2;
}

if (!new Amazon.Runtime.CredentialManagement.CredentialProfileStoreChain().TryGetAWSCredentials(options.Profile, out var credentials))
{
    Console.Error.WriteLine($"AWS profile '{options.Profile}' not found.");
    return 2;
}

if (args.Contains("--drive"))
{
    var pairing = new Litos.VoiceDrive.Core.Link.PhonePairing(options.RequestsUrl, options.RepliesUrl, options.DeviceId, "", "", DateTimeOffset.Now);
    return await DriveMode.RunAsync(options.Profile, pairing, credentials);
}

using var sqs = new AmazonSQSClient(credentials, RegionEndpoint.GetBySystemName(region));
var sessionId = Guid.NewGuid().ToString("n");
var clock = Stopwatch.StartNew();
string? currentTurnId = null;
long sentAtMs = 0;
var turnDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
using var quit = new CancellationTokenSource();

Console.WriteLine($"Session {sessionId}");
var receiver = Task.Run(() => ReceiveLoopAsync(quit.Token));

if (options.Say is not null)
{
    await SendTurnAsync(options.Say);
    var finished = await Task.WhenAny(turnDone.Task, Task.Delay(TimeSpan.FromSeconds(options.TimeoutSeconds)));
    await quit.CancelAsync();
    return finished == turnDone.Task && turnDone.Task.Result ? 0 : 1;
}

Console.WriteLine("Type to talk. /ping, /cancel, /quit.");
while (Console.ReadLine() is { } line)
{
    var text = line.Trim();
    if (text.Length == 0)
        continue;
    if (text == "/quit")
        break;

    if (text == "/ping")
        await SendAsync(VoiceRequest.Ping(options.DeviceId, sessionId, NewTurnId(), DateTimeOffset.UtcNow));
    else if (text == "/cancel" && currentTurnId is not null)
        await SendAsync(VoiceRequest.Cancel(options.DeviceId, sessionId, currentTurnId, DateTimeOffset.UtcNow));
    else
        await SendTurnAsync(text);
}

await quit.CancelAsync();
return 0;

async Task SendTurnAsync(string text)
{
    turnDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    await SendAsync(VoiceRequest.Turn(options.DeviceId, sessionId, NewTurnId(), text, DateTimeOffset.UtcNow));
}

string NewTurnId()
{
    currentTurnId = Guid.NewGuid().ToString("n");
    return currentTurnId;
}

async Task SendAsync(VoiceRequest request)
{
    var before = clock.ElapsedMilliseconds;
    await sqs.SendMessageAsync(new SendMessageRequest
    {
        QueueUrl = options.RequestsUrl,
        MessageBody = VoiceProtocol.Serialize(request),
        MessageGroupId = request.SessionId,
        MessageDeduplicationId = request.DeduplicationId,
    });
    // Timings count from send success, the same point the phone's "not answering" timer starts (§5).
    sentAtMs = clock.ElapsedMilliseconds;
    Console.WriteLine($"  [{request.Type} sent in {sentAtMs - before} ms]");
}

async Task ReceiveLoopAsync(CancellationToken ct)
{
    var acked = false;
    while (!ct.IsCancellationRequested)
    {
        ReceiveMessageResponse response;
        try
        {
            response = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
            {
                QueueUrl = options.RepliesUrl,
                WaitTimeSeconds = 20,
                MaxNumberOfMessages = 10,
            }, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var replies = new List<VoiceReply>();
        foreach (var message in response.Messages ?? [])
        {
            await sqs.DeleteMessageAsync(options.RepliesUrl, message.ReceiptHandle, CancellationToken.None);
            if (VoiceProtocol.TryDeserialize<VoiceReply>(message.Body) is { } reply)
                replies.Add(reply);
        }

        foreach (var reply in replies.OrderBy(r => r.Seq))
        {
            if (reply.TurnId != currentTurnId)
                continue; // an older turn's reply: the phone drops these too

            var elapsed = clock.ElapsedMilliseconds - sentAtMs;
            Console.WriteLine(reply.Text is null
                ? $"  [{reply.Type} +{elapsed} ms]"
                : $"  [{reply.Type} +{elapsed} ms] {reply.Text}");

            if (reply.Type == VoiceReplyTypes.Ack)
                acked = true;
            if (reply.Type == VoiceReplyTypes.Done)
                turnDone.TrySetResult(acked);
        }
    }
}

static CliOptions? ParseArgs(string[] args)
{
    string? Get(string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    var requests = Get("--requests");
    var replies = Get("--replies");
    var device = Get("--device");
    var profile = Get("--profile");
    if (requests is null || replies is null || device is null || profile is null)
        return null;

    return new CliOptions(profile, requests, replies, device, Get("--say"), int.TryParse(Get("--timeout"), out var t) ? t : 180);
}

sealed record CliOptions(string Profile, string RequestsUrl, string RepliesUrl, string DeviceId, string? Say, int TimeoutSeconds);
