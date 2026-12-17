using System.Text.Json;
using System.Threading.Channels;
using Litos.Agent.Messages;
using Litos.Agent.Session;
using Litos.Agent.Streaming;
using Litos.Agent.Tools;
using Litos.VoiceDrive.Contracts;
using Microsoft.Extensions.Logging;

namespace Litos.Api.Channels.Voice;

/// <summary>A background job as the voice tools report it.</summary>
public sealed record VoiceJobInfo(string Id, string Title, DateTimeOffset StartedAt);

/// <summary>
/// Background jobs for a voice drive (docs/ReadMe_VoiceDriveConversation.md §4.3): work that would keep the
/// driver waiting (making a file, a long search) runs as its own AgentWorker turn while the voice turn ends,
/// so the next question is answered rather than steered into the work. When a job ends, the phone gets a
/// <c>notice</c> on the voice session with one spoken line.
///
/// Each job has its own owner and session id, so nothing else ever steers into it, and its own
/// cancellation, so the phone cancelling or finishing a voice turn never stops it; only
/// <see cref="Stop"/> or host shutdown does. It runs inside ChannelContext "voice" with the driver's
/// device id, so voice.json still gates its tools and send_to_phone still reaches the phone.
///
/// AgentWorker comes in as a factory: the worker's tool registry holds the job tools, which hold this.
/// </summary>
public sealed class VoiceJobs(Func<AgentWorker> worker, IVoiceQueue queue, ILogger<VoiceJobs> logger, Func<DateTimeOffset>? clock = null)
{
    public static SessionOwner Owner { get; } = new("voice-job");

    /// <summary>More than this at once would be more than a driver can keep track of.</summary>
    public const int MaxRunning = 3;

    /// <summary>How a job's final message marks the one line to say to the driver.</summary>
    public const string DriverLinePrefix = "For the driver:";

    /// <summary>Added to a job's system prompt in place of the voice guidelines (VoiceSystemPromptProvider).</summary>
    public const string Guidelines =
        """
        Background job:
        - You are doing a piece of work in the background for a user who is driving. Nobody reads your messages while you work, so don't ask questions: make sensible choices and finish the job.
        - If you make a file the user will want, send it to their phone with send_to_phone.
        - End your final message with one line that starts "For the driver:" followed by one or two short spoken sentences saying what happened, for example "For the driver: Your trip expenses PDF is ready. I've sent it to your phone." or "For the driver: I couldn't finish the PDF because the folder was empty." No markdown in that line.
        """;

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, RunningJob> _running = [];

    /// <summary>The jobs running for <paramref name="deviceId"/>, oldest first; a stopped one is gone at once, though its turn may take a moment to unwind.</summary>
    public IReadOnlyList<VoiceJobInfo> Running(string deviceId)
    {
        lock (_lock)
            return [.. _running.Values.Where(j => j.DeviceId == deviceId && !j.StoppedByUser).OrderBy(j => j.Info.StartedAt).Select(j => j.Info)];
    }

    /// <summary>Starts a job and returns at once; null when <see cref="MaxRunning"/> jobs are already running.</summary>
    public async Task<VoiceJobInfo?> StartAsync(string title, string instructions, string voiceSessionId, string deviceId)
    {
        var job = new RunningJob(new VoiceJobInfo(Guid.NewGuid().ToString("N")[..8], title, _clock()), voiceSessionId, deviceId);
        lock (_lock)
        {
            // A stopped job may take a moment to unwind; it no longer counts.
            if (_running.Values.Count(j => !j.StoppedByUser) >= MaxRunning)
            {
                job.Cancellation.Dispose();
                return null;
            }
            _running[job.Info.Id] = job;
        }

        ChannelReader<AgentEvent>? events = null;
        try
        {
            await ChannelContext.RunAsAsync(VoiceSessionDriver.ChannelName, deviceId, () =>
            {
                events = worker().StartOrSteerTurn(Owner, $"job-{job.Info.Id}", [new TextBlock(instructions)], job.Cancellation.Token, out _);
                return Task.CompletedTask;
            });
        }
        catch
        {
            lock (_lock)
                _running.Remove(job.Info.Id);
            job.Cancellation.Dispose();
            throw;
        }

        logger.LogInformation("Voice job {JobId} started: {Title}", job.Info.Id, title);
        // A fresh session id is never active, so the turn always starts and events is set.
        _ = WatchAsync(job, events!);
        return job.Info;
    }

    /// <summary>
    /// Stops the running jobs for <paramref name="deviceId"/> whose id is <paramref name="which"/> or whose title
    /// contains it; with no <paramref name="which"/>, the only running job. Returns what was stopped. A stopped
    /// job sends no notice: the voice turn that stopped it says so.
    /// </summary>
    public IReadOnlyList<VoiceJobInfo> Stop(string deviceId, string? which)
    {
        List<RunningJob> stopping;
        lock (_lock)
        {
            var mine = _running.Values.Where(j => j.DeviceId == deviceId && !j.StoppedByUser).ToList();
            stopping = string.IsNullOrWhiteSpace(which)
                ? mine.Count == 1 ? mine : []
                : mine.Where(j => j.Info.Id == which || j.Info.Title.Contains(which.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var job in stopping)
                job.StoppedByUser = true;
        }

        foreach (var job in stopping)
        {
            try
            {
                job.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It finished just now; being marked stopped, it sends no notice either way.
            }
            logger.LogInformation("Voice job {JobId} stopped: {Title}", job.Info.Id, job.Info.Title);
        }
        return [.. stopping.Select(j => j.Info)];
    }

    private async Task WatchAsync(RunningJob job, ChannelReader<AgentEvent> events)
    {
        string? lastText = null;
        Exception? error = null;
        try
        {
            await foreach (var evt in events.ReadAllAsync(CancellationToken.None))
            {
                switch (evt)
                {
                    case MessageCompleted completed:
                        var text = string.Concat(completed.Message.Content.OfType<TextBlock>().Select(t => t.Text));
                        if (text.Length > 0)
                            lastText = text;
                        break;
                    case ErrorOccurred failed:
                        error = failed.Exception;
                        break;
                }
            }

            if (error is not null)
                logger.LogWarning(error, "Voice job {JobId} ({Title}) failed: {Message}", job.Info.Id, job.Info.Title, error.Message);

            bool stopped;
            lock (_lock)
                stopped = job.StoppedByUser;
            if (!stopped)
            {
                var notice = NoticeFor(job.Info.Title, lastText, failed: error is not null || job.Cancellation.IsCancellationRequested);
                await queue.SendReplyAsync(VoiceReply.ForNotice(notice), job.VoiceSessionId, CancellationToken.None);
                logger.LogInformation("Voice job {JobId} finished: {Notice}", job.Info.Id, notice);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Voice job {JobId} could not report back", job.Info.Id);
        }
        finally
        {
            lock (_lock)
                _running.Remove(job.Info.Id);
            job.Cancellation.Dispose();
        }
    }

    /// <summary>
    /// The line spoken when a job ends: its own "For the driver:" line when it wrote one (it knows best what
    /// happened), else a plain line from the title.
    /// </summary>
    internal static string NoticeFor(string title, string? lastText, bool failed)
    {
        if (DriverLine(lastText) is { } line)
            return line;
        return failed || lastText is null
            ? $"I couldn't finish {title}."
            : $"{char.ToUpperInvariant(title[0])}{title[1..]} is ready.";
    }

    /// <summary>The first non-empty line after the last "For the driver:" in <paramref name="text"/>, made speakable; else null.</summary>
    internal static string? DriverLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        var at = text.LastIndexOf(DriverLinePrefix, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return null;
        // Normally on the same line; some models put the sentence on the next one.
        var line = text[(at + DriverLinePrefix.Length)..]
            .Split('\n')
            .Select(l => SpeakableText.Clean(l).Trim(' ', '*', '_'))
            .FirstOrDefault(l => l.Length > 0);
        return string.IsNullOrEmpty(line) ? null : line;
    }

    private sealed class RunningJob(VoiceJobInfo info, string voiceSessionId, string deviceId)
    {
        public VoiceJobInfo Info { get; } = info;
        public string VoiceSessionId { get; } = voiceSessionId;
        public string DeviceId { get; } = deviceId;
        public CancellationTokenSource Cancellation { get; } = new();

        /// <summary>Guarded by VoiceJobs._lock.</summary>
        public bool StoppedByUser { get; set; }
    }
}

/// <summary>The three tools that let the voice session hand work off and keep track of it (§4.3).</summary>
public static class VoiceJobTools
{
    public const string StartName = "start_background_job";
    public const string ListName = "list_background_jobs";
    public const string StopName = "stop_background_job";

    public static IReadOnlySet<string> Names { get; } = new HashSet<string>(StringComparer.Ordinal) { StartName, ListName, StopName };

    /// <summary>The voice session's device and session id, or an error when this isn't the voice session itself (a job can't manage jobs).</summary>
    internal static (string DeviceId, string SessionId)? VoiceSession() =>
        ChannelContext.Current == VoiceSessionDriver.ChannelName
        && ChannelContext.Owner == VoiceSessionDriver.Owner
        && ChannelContext.ChannelId is { } deviceId
        && ChannelContext.SessionId is { } sessionId
            ? (deviceId, sessionId)
            : null;

    internal static ToolResult NotInVoice(string name) =>
        ToolResult.Error($"{name} is only available in a voice drive's own conversation.");

    internal static string Describe(VoiceJobInfo job, DateTimeOffset now)
    {
        var minutes = (int)(now - job.StartedAt).TotalMinutes;
        var age = minutes < 1 ? "under a minute" : minutes == 1 ? "1 minute" : $"{minutes} minutes";
        return $"{job.Title} (id {job.Id}), running for {age}";
    }
}

public sealed class StartBackgroundJobTool(VoiceJobs jobs) : ITool
{
    public string Name => VoiceJobTools.StartName;

    public string Description =>
        "During a voice drive, start work that will take more than about 20 seconds (making a file, a long search, "
        + "a calculation over many files) in the background, so the conversation can go on. Returns at once; when "
        + "the job finishes the user's phone says so. The job runs in a separate session that cannot see this "
        + "conversation, so the instructions must say everything it needs: what to make, from which files, in "
        + "which format, and whether to send the result to the phone. After calling it, tell the user in one short "
        + "sentence that you'll do it in the background.";

    public JsonElement ParameterSchema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            title = new { type = "string", description = "A short spoken name for the job, as a noun phrase: \"the trip expenses PDF\"." },
            instructions = new { type = "string", description = "Complete, self-contained instructions for the job." },
        },
        required = new[] { "title", "instructions" },
    });

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken ct)
    {
        if (VoiceJobTools.VoiceSession() is not { } voice)
            return VoiceJobTools.NotInVoice(Name);

        var title = arguments.GetStringOrNull("title")?.Trim();
        var instructions = arguments.GetStringOrNull("instructions")?.Trim();
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(instructions))
            return ToolResult.Error("Both 'title' and 'instructions' are required.");

        var job = await jobs.StartAsync(title, instructions, voice.SessionId, voice.DeviceId);
        return job is null
            ? ToolResult.Error($"{VoiceJobs.MaxRunning} background jobs are already running. Tell the user, and offer to stop one.")
            : ToolResult.Ok($"Started {job.Title} in the background (id {job.Id}). The phone will announce when it's done.");
    }
}

public sealed class ListBackgroundJobsTool(VoiceJobs jobs, Func<DateTimeOffset>? clock = null) : ITool
{
    public string Name => VoiceJobTools.ListName;

    public string Description =>
        "During a voice drive, list the background jobs still running, with how long each has run. Use it when the "
        + "user asks what you're working on.";

    public JsonElement ParameterSchema { get; } = JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });

    public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken ct)
    {
        if (VoiceJobTools.VoiceSession() is not { } voice)
            return Task.FromResult(VoiceJobTools.NotInVoice(Name));

        var now = (clock ?? (() => DateTimeOffset.UtcNow))();
        var running = jobs.Running(voice.DeviceId);
        return Task.FromResult(ToolResult.Ok(running.Count == 0
            ? "No background jobs are running."
            : "Running: " + string.Join("; ", running.Select(j => VoiceJobTools.Describe(j, now))) + "."));
    }
}

public sealed class StopBackgroundJobTool(VoiceJobs jobs) : ITool
{
    public string Name => VoiceJobTools.StopName;

    public string Description =>
        "During a voice drive, stop a running background job. Give part of its title (\"PDF\") or its id; leave it "
        + "out when only one job is running.";

    public JsonElement ParameterSchema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            which = new { type = "string", description = "Part of the job's title, or its id." },
        },
    });

    public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken ct)
    {
        if (VoiceJobTools.VoiceSession() is not { } voice)
            return Task.FromResult(VoiceJobTools.NotInVoice(Name));

        var stopped = jobs.Stop(voice.DeviceId, arguments.GetStringOrNull("which"));
        if (stopped.Count > 0)
            return Task.FromResult(ToolResult.Ok("Stopped " + string.Join(" and ", stopped.Select(j => j.Title)) + "."));

        var running = jobs.Running(voice.DeviceId);
        return Task.FromResult(ToolResult.Error(running.Count == 0
            ? "No background jobs are running."
            : "Say which job to stop. Running: " + string.Join("; ", running.Select(j => $"{j.Title} (id {j.Id})")) + "."));
    }
}
