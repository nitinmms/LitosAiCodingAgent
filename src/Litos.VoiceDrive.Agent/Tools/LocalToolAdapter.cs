using System.Text.Json;
using Litos.Agent.Tools;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Agent.Tools;

/// <summary>
/// One of the live model's own phone functions (notes, remind) as a tool for Litos too, so a request that mixes them
/// with other work ("make a PDF of my shopping list") can use them. Same code, same results.
/// </summary>
public sealed class LocalToolAdapter(LocalTool tool) : ITool
{
    public string Name => tool.Name;
    public string Description => tool.Description;
    public JsonElement ParameterSchema { get; } = JsonSerializer.SerializeToElement(tool.Parameters);

    public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken ct) =>
        Task.FromResult(ToolResult.Ok(tool.Run(arguments.ValueKind == JsonValueKind.Undefined ? "{}" : arguments.GetRawText())));
}
