using System.Globalization;
using System.Text.Json;
using Litos.Agent.Tools;

namespace Litos.VoiceDrive.Agent.Tools;

/// <summary>A tool for Litos on the phone: name, description and a JSON schema built from an anonymous object.</summary>
public abstract class PhoneTool : ITool
{
    protected PhoneTool(string name, string description, object schema)
    {
        Name = name;
        Description = description;
        ParameterSchema = JsonSerializer.SerializeToElement(schema);
    }

    public string Name { get; }
    public string Description { get; }
    public JsonElement ParameterSchema { get; }

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken ct)
    {
        try
        {
            return await RunAsync(new Args(arguments), ct);
        }
        catch (ToolProblem problem)
        {
            return ToolResult.Error(problem.Message);
        }
    }

    protected abstract Task<ToolResult> RunAsync(Args args, CancellationToken ct);

    /// <summary>A problem the model can act on, returned as the tool's error.</summary>
    public sealed class ToolProblem(string message) : Exception(message);

    /// <summary>Arguments as the model sent them: tolerant of numbers sent as strings and the like.</summary>
    public readonly struct Args(JsonElement element)
    {
        public JsonElement Element => element;

        public bool Has(string name, out JsonElement value)
        {
            value = default;
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;
        }

        public string? Str(string name) => Has(name, out var v)
            ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()) is { } s && !string.IsNullOrWhiteSpace(s) ? s : null
            : null;

        public string Required(string name) => Str(name) ?? throw new ToolProblem($"'{name}' is required.");

        public int? Int(string name) => Has(name, out var v)
            ? v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? (int)Math.Round(d)
            : v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? (int)Math.Round(p) : null
            : null;

        public bool Bool(string name) => Has(name, out var v)
            && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b));

        public IReadOnlyList<string> Strs(string name) => Has(name, out var v)
            ? v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText())]
            : v.ValueKind == JsonValueKind.String ? [.. v.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : []
            : [];
    }
}
