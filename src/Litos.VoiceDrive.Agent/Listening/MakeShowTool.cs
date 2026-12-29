using Litos.Agent.Tools;
using Litos.VoiceDrive.Agent.Tools;

namespace Litos.VoiceDrive.Agent.Listening;

/// <summary>make_show: Litos starts a show for the driver in the background; they are asked whether to play it when its first part is ready.</summary>
/// <param name="ready">The show can start.</param>
/// <param name="failed">It couldn't be made, and why.</param>
public sealed class MakeShowTool(ShowMaker shows, Action<ListeningItem> ready, Action<string> failed) : PhoneTool("make_show",
    "Make a spoken show (a podcast of the driver's own) with two hosts, on a topic, on files and web links the driver shared (several at once is fine), or on both; a debate; a look back at "
    + "their week from the work log; or news on topics. It is made in the background: the driver is told when it is ready, and can break in and talk to the hosts.",
    new
    {
        type = "object",
        properties = new
        {
            topic = new { type = "string", description = "What it is about. For news, the topics separated by commas. May be left out when files say it all." },
            files = new { type = "array", items = new { type = "string" }, description = "The shared files and links to make it from: their names from shared_files. Leave out if none were meant." },
            style = new { type = "string", @enum = ShowStyle.All, description = "explain (the usual), debate, week (their own week), or news." },
            minutes = new { type = "integer", description = "How long, 3 to 20; 8 if not said." },
            wishes = new { type = "string", description = "Anything else the driver asked for: the angle, what to dwell on, the language." },
            search_too = new { type = "boolean", description = "With files: also look on the web for what others say." },
        },
    })
{
    int _making;

    protected override Task<ToolResult> RunAsync(Args args, CancellationToken ct)
    {
        var style = args.Str("style")?.ToLowerInvariant() ?? ShowStyle.Explain;
        if (!ShowStyle.All.Contains(style)) throw new ToolProblem("'style' must be explain, debate, week or news.");
        var request = new ShowRequest(args.Str("topic")?.Trim() ?? "", args.Strs("files"), style, args.Int("minutes") ?? 8, args.Str("wishes")?.Trim() ?? "", args.Bool("search_too"));
        if (request.Topic.Length == 0 && request.Files.Count == 0 && style != ShowStyle.Week) throw new ToolProblem("Give a topic, or the files or links it is about.");
        return Task.FromResult(Start(request) ? ToolResult.Ok("The show is being made. Say it has started, takes a minute or two, and that they will be asked whether to play it when it's ready.")
            : ToolResult.Error("A show is being made already. Say so; the next can be asked for once it's ready."));
    }

    /// <summary>Starts making it; false when one is being made already.</summary>
    public bool Start(ShowRequest request)
    {
        if (Interlocked.Exchange(ref _making, 1) == 1) return false;
        _ = Task.Run(async () =>
        {
            try
            {
                ready(await shows.CreateAsync(request, CancellationToken.None));
            }
            catch (ShowProblem ex)
            {
                failed(ex.Message);
            }
            catch (Exception ex)
            {
                failed($"Something went wrong making the show ({ex.GetType().Name}).");
            }
            finally
            {
                Interlocked.Exchange(ref _making, 0);
            }
        });
        return true;
    }

    public bool Making => Volatile.Read(ref _making) == 1;
}
