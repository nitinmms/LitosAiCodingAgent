using Litos.Agent.Tools;
using Litos.VoiceDrive.Agent.Tools;

namespace Litos.VoiceDrive.Agent;

/// <summary>A background job as the tools report it.</summary>
public sealed record JobInfo(string Id, string Title, DateTimeOffset StartedAt);

/// <summary>
/// Background jobs on the phone (the PC's VoiceJobs, moved; §4.1): work that would keep the driver waiting runs as its
/// own turn while the live conversation carries on, and when it ends the driver is told in one spoken line. Jobs finish
/// while the app is alive: during a drive, the foreground service keeps it so (open question 5).
/// </summary>
public sealed class PhoneJobs(PhoneLitos litos, Action<string> notice, Action<string> log, TimeProvider clock)
{
    public const int MaxRunning = 3;
    public const string DriverLinePrefix = "For the driver:";

    readonly object _gate = new();
    readonly Dictionary<string, (JobInfo Info, CancellationTokenSource Stop, Task Run)> _running = new();

    public IReadOnlyList<JobInfo> Running
    {
        get { lock (_gate) return [.. _running.Values.Select(j => j.Info).OrderBy(j => j.StartedAt)]; }
    }

    /// <summary>For tests: the jobs' turns.</summary>
    internal Task WhenAllDoneAsync()
    {
        lock (_gate) return Task.WhenAll(_running.Values.Select(j => j.Run));
    }

    public JobInfo? Start(string title, string instructions)
    {
        var info = new JobInfo(Guid.NewGuid().ToString("N")[..8], title.Trim(), clock.GetUtcNow());
        var stop = new CancellationTokenSource();
        lock (_gate)
        {
            if (_running.Count >= MaxRunning) return null;
            var run = Task.Run(() => RunAsync(info, instructions, stop));
            _running[info.Id] = (info, stop, run);
        }
        log($"Background job started: {info.Title}");
        return info;
    }

    async Task RunAsync(JobInfo info, string instructions, CancellationTokenSource stop)
    {
        try
        {
            var result = await litos.RunTurnAsync("job-" + info.Id, TurnKind.Job, instructions, stop.Token, litos.ToolsFor(TurnKind.Job));
            if (stop.IsCancellationRequested) return; // stopped: the conversation that stopped it said so
            notice(DriverLine(result.Text, info.Title, result.Ok));
            log($"Background job finished: {info.Title}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            log($"Background job {info.Title} failed: {ex.GetType().Name}: {ex.Message}");
            notice($"I couldn't finish {info.Title}.");
        }
        finally
        {
            lock (_gate) _running.Remove(info.Id);
            stop.Dispose();
        }
    }

    /// <summary>The line after "For the driver:", or a plain line about the job.</summary>
    public static string DriverLine(string text, string title, bool ok)
    {
        var line = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith(DriverLinePrefix, StringComparison.OrdinalIgnoreCase));
        if (line is not null) return line[DriverLinePrefix.Length..].Trim();
        return ok ? $"{title} is done." : $"I couldn't finish {title}.";
    }

    public IReadOnlyList<JobInfo> Stop(string? which)
    {
        List<(JobInfo Info, CancellationTokenSource Stop, Task Run)> stopping;
        lock (_gate)
        {
            var all = _running.Values.ToList();
            stopping = string.IsNullOrWhiteSpace(which)
                ? all.Count == 1 ? all : []
                : [.. all.Where(j => j.Info.Id == which || j.Info.Title.Contains(which.Trim(), StringComparison.OrdinalIgnoreCase))];
        }
        foreach (var job in stopping)
        {
            try { job.Stop.Cancel(); } catch (ObjectDisposedException) { }
        }
        return [.. stopping.Select(j => j.Info)];
    }

    public void StopAll()
    {
        lock (_gate)
            foreach (var job in _running.Values)
                try { job.Stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    public IReadOnlyList<ITool> Tools() => [new StartTool(this), new ListTool(this), new StopTool(this)];

    sealed class StartTool(PhoneJobs jobs) : PhoneTool("start_background_job",
        "Start work that will take more than about 20 seconds (a long document, much searching, many files) as a background job, so the driver isn't kept waiting. The driver is told when it's done.",
        new
        {
            type = "object",
            properties = new
            {
                title = new { type = "string", description = "A short name for it, e.g. \"trip expenses PDF\"." },
                instructions = new { type = "string", description = "Everything the job needs to know: what to make or find, with all details from the conversation, since it can't see the conversation or ask." },
            },
            required = new[] { "title", "instructions" },
        })
    {
        protected override Task<ToolResult> RunAsync(Args args, CancellationToken ct) =>
            Task.FromResult(jobs.Start(args.Required("title"), args.Required("instructions")) is { } job
                ? ToolResult.Ok($"Started background job {job.Id}: {job.Title}. Say it's started and the driver will be told when it's ready.")
                : ToolResult.Error($"{MaxRunning} jobs are already running. Say so, and offer to stop one."));
    }

    sealed class ListTool(PhoneJobs jobs) : PhoneTool("list_background_jobs", "The background jobs running now.", new { type = "object", properties = new { } })
    {
        protected override Task<ToolResult> RunAsync(Args args, CancellationToken ct)
        {
            var running = jobs.Running;
            return Task.FromResult(ToolResult.Ok(running.Count == 0 ? "No background jobs are running."
                : string.Join("\n", running.Select(j => $"{j.Id}: {j.Title}, for {Math.Max(1, (int)(jobs.Now - j.StartedAt).TotalMinutes)} min"))));
        }
    }

    sealed class StopTool(PhoneJobs jobs) : PhoneTool("stop_background_job", "Stop a background job, by its id or words from its title; with neither, the only one running.",
        new { type = "object", properties = new { which = new { type = "string" } } })
    {
        protected override Task<ToolResult> RunAsync(Args args, CancellationToken ct)
        {
            var stopped = jobs.Stop(args.Str("which"));
            return Task.FromResult(stopped.Count == 0 ? ToolResult.Error("No running job matches. Use list_background_jobs.")
                : ToolResult.Ok("Stopped: " + string.Join(", ", stopped.Select(j => j.Title)) + "."));
        }
    }

    DateTimeOffset Now => clock.GetUtcNow();
}
