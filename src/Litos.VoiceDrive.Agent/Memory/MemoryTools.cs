using System.Globalization;
using Litos.Agent.Tools;
using Litos.VoiceDrive.Agent.Tools;

namespace Litos.VoiceDrive.Agent.Memory;

/// <summary>
/// The memory tools, with the PC's names (memory_store, memory_search, memory_list, memory_update, memory_delete), so
/// the memory prompts carry over unchanged (§4.4).
/// </summary>
public static class MemoryTools
{
    public static IReadOnlyList<ITool> All(MemoryStore store) =>
        [new StoreTool(store), new SearchTool(store), new ListTool(store), new UpdateTool(store), new DeleteTool(store)];

    /// <summary>Only search and list: for turns that read memory but must not change it (preparing the briefing).</summary>
    public static IReadOnlyList<ITool> ReadOnly(MemoryStore store) => [new SearchTool(store), new ListTool(store)];

    static string Line(MemoryItem m) =>
        $"[{m.Id}] {m.Content}" + (m.Tags.Count > 0 ? $" (tags: {string.Join(", ", m.Tags)})" : "")
        + $" — {m.Updated.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture)}";

    static string Lines(IReadOnlyList<MemoryItem> items, string none) => items.Count == 0 ? none : string.Join("\n", items.Select(Line));

    sealed class StoreTool(MemoryStore store) : PhoneTool("memory_store",
        "Save one lasting fact about the user to long-term memory (a name, a preference, a plan, a date). One fact per call, in a short sentence. Search first so you don't save what is already there.",
        new
        {
            type = "object",
            properties = new
            {
                content = new { type = "string", description = "The fact, in a short sentence." },
                tags = new { type = "array", items = new { type = "string" }, description = "A few words to group it, e.g. family, work." },
            },
            required = new[] { "content" },
        })
    {
        protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
        {
            var item = await store.StoreAsync(args.Required("content"), args.Strs("tags"), ct);
            return ToolResult.Ok($"Saved as memory {item.Id}.");
        }
    }

    sealed class SearchTool(MemoryStore store) : PhoneTool("memory_search",
        "Search long-term memory by meaning and by keywords. Returns the closest memories with their ids.",
        new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string", description = "What to look for, in a few words." },
                limit = new { type = "integer", description = "At most this many (default 8)." },
            },
            required = new[] { "query" },
        })
    {
        protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct) =>
            ToolResult.Ok(Lines(await store.SearchAsync(args.Required("query"), args.Int("limit") ?? 8, ct), "Nothing in memory matches."));
    }

    sealed class ListTool(MemoryStore store) : PhoneTool("memory_list",
        "List the newest memories, optionally only those with a tag.",
        new
        {
            type = "object",
            properties = new
            {
                limit = new { type = "integer", description = "At most this many (default 20)." },
                tag = new { type = "string" },
            },
        })
    {
        protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct) =>
            ToolResult.Ok(Lines(await store.ListAsync(args.Int("limit") ?? 20, args.Str("tag"), ct), "Memory is empty."));
    }

    sealed class UpdateTool(MemoryStore store) : PhoneTool("memory_update",
        "Change a memory that is out of date, by its id from memory_search or memory_list.",
        new
        {
            type = "object",
            properties = new
            {
                id = new { type = "integer" },
                content = new { type = "string", description = "The new text." },
                tags = new { type = "array", items = new { type = "string" } },
            },
            required = new[] { "id" },
        })
    {
        protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
        {
            var id = args.Int("id") ?? throw new ToolProblem("'id' is required.");
            var tags = args.Has("tags", out _) ? args.Strs("tags") : null;
            return await store.UpdateAsync(id, args.Str("content"), tags, ct) is { } item
                ? ToolResult.Ok($"Memory {item.Id} updated.")
                : ToolResult.Error($"There's no memory {id}.");
        }
    }

    sealed class DeleteTool(MemoryStore store) : PhoneTool("memory_delete",
        "Forget a memory, by its id, when the user asks or it is wrong.",
        new { type = "object", properties = new { id = new { type = "integer" } }, required = new[] { "id" } })
    {
        protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
        {
            var id = args.Int("id") ?? throw new ToolProblem("'id' is required.");
            return await store.DeleteAsync(id, ct) ? ToolResult.Ok($"Memory {id} forgotten.") : ToolResult.Error($"There's no memory {id}.");
        }
    }
}
