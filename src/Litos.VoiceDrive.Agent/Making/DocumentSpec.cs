using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>The kinds of file Litos makes on the phone (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.6).</summary>
public enum DocFormat { Pdf, Docx, Xlsx, Pptx, Csv, Markdown, Text }

/// <summary>One cell of a table: its text, and its number when it is one. Text starting "=" is a formula in a spreadsheet.</summary>
public sealed record Cell(string Text, double? Number = null)
{
    public bool IsFormula => Number is null && Text.StartsWith('=') && Text.Length > 1;

    public static Cell Of(JsonNode? node) => node switch
    {
        null => new Cell(""),
        JsonValue v when v.TryGetValue<double>(out var d) => new Cell(d.ToString("0.##########", CultureInfo.InvariantCulture), d),
        JsonValue v when v.TryGetValue<bool>(out var b) => new Cell(b ? "Yes" : "No"),
        JsonValue v => new Cell(v.ToString()),
        _ => new Cell(node.ToJsonString()),
    };
}

public sealed record ChartSeries(string Name, IReadOnlyList<double> Values);

/// <summary>A chart: bar, line or pie, over labels, one value per label per series (a pie uses the first series).</summary>
public sealed record ChartSpec(string Kind, string? Title, IReadOnlyList<string> Labels, IReadOnlyList<ChartSeries> Series)
{
    public static readonly string[] Kinds = ["bar", "line", "pie"];
}

/// <summary>One block of a document, in order. Which fields are used depends on <see cref="Kind"/>.</summary>
public static class BlockKind
{
    public const string Heading = "heading", Paragraph = "paragraph", Bullets = "bullets", Table = "table", Chart = "chart",
        Image = "image", PageBreak = "page_break", Notes = "notes";
}

public sealed record DocBlock(string Kind)
{
    public string Text { get; init; } = "";
    public int Level { get; init; } = 1;
    public IReadOnlyList<string> Items { get; init; } = [];
    public bool Numbered { get; init; }
    public IReadOnlyList<string> Columns { get; init; } = [];
    public IReadOnlyList<IReadOnlyList<Cell>> Rows { get; init; } = [];
    public string? Name { get; init; }
    public ChartSpec? Chart { get; init; }

    /// <summary>For an image: the file's path on the phone, found from the name the model gave.</summary>
    public string? ImagePath { get; init; }
}

/// <summary>What make_document (and run_script's makeDocument) asks for: a format, a name, a title and the blocks.</summary>
public sealed record DocumentSpec(DocFormat Format, string FileName, string? Title, IReadOnlyList<DocBlock> Blocks)
{
    public const int MaxBlocks = 2000, MaxRows = 50_000;

    public static string Extension(DocFormat format) => format switch
    {
        DocFormat.Pdf => ".pdf",
        DocFormat.Docx => ".docx",
        DocFormat.Xlsx => ".xlsx",
        DocFormat.Pptx => ".pptx",
        DocFormat.Csv => ".csv",
        DocFormat.Markdown => ".md",
        _ => ".txt",
    };

    public static DocFormat? FormatOf(string? name) => name?.Trim().TrimStart('.').ToLowerInvariant() switch
    {
        "pdf" => DocFormat.Pdf,
        "docx" or "word" or "doc" => DocFormat.Docx,
        "xlsx" or "excel" or "xls" or "spreadsheet" => DocFormat.Xlsx,
        "pptx" or "powerpoint" or "ppt" or "slides" => DocFormat.Pptx,
        "csv" => DocFormat.Csv,
        "md" or "markdown" => DocFormat.Markdown,
        "txt" or "text" => DocFormat.Text,
        _ => null,
    };

    /// <summary>The JSON schema of a document, shared by make_document and the script helpers' description.</summary>
    public static object Schema => new
    {
        type = "object",
        properties = new
        {
            format = new { type = "string", @enum = new[] { "pdf", "docx", "xlsx", "pptx", "csv", "md", "txt" } },
            file_name = new { type = "string", description = "A short name for the file, without the extension." },
            title = new { type = "string" },
            blocks = new
            {
                type = "array",
                description = "The content in order. In pptx each heading starts a new slide; in xlsx each table is a sheet (named by 'name' or the heading before it).",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        type = new { type = "string", @enum = new[] { BlockKind.Heading, BlockKind.Paragraph, BlockKind.Bullets, BlockKind.Table, BlockKind.Chart, BlockKind.Image, BlockKind.PageBreak, BlockKind.Notes } },
                        text = new { type = "string", description = "heading, paragraph, notes (pptx speaker notes)" },
                        level = new { type = "integer", description = "heading: 1 to 3" },
                        items = new { type = "array", items = new { type = "string" }, description = "bullets" },
                        numbered = new { type = "boolean" },
                        columns = new { type = "array", items = new { type = "string" }, description = "table" },
                        rows = new { type = "array", items = new { type = "array" }, description = "table: numbers as numbers; in xlsx \"=SUM(B2:B5)\" is a formula" },
                        name = new { type = "string", description = "table: the sheet's name in xlsx" },
                        chart_type = new { type = "string", @enum = ChartSpec.Kinds },
                        labels = new { type = "array", items = new { type = "string" } },
                        series = new
                        {
                            type = "array",
                            items = new { type = "object", properties = new { name = new { type = "string" }, values = new { type = "array", items = new { type = "number" } } } },
                        },
                        file = new { type = "string", description = "image: the name of a photo the driver shared or an image Litos made" },
                    },
                    required = new[] { "type" },
                },
            },
        },
        required = new[] { "format", "file_name", "blocks" },
    };

    /// <summary>Reads a document from the model's JSON; <paramref name="image"/> finds an image's path from its name.</summary>
    public static DocumentSpec Parse(JsonNode? json, Func<string, string?> image)
    {
        if (json is not JsonObject o) throw new MakeProblem("The document must be an object with format, file_name and blocks.");
        var format = FormatOf(Str(o, "format")) ?? throw new MakeProblem("'format' must be pdf, docx, xlsx, pptx, csv, md or txt.");
        var name = Str(o, "file_name") ?? Str(o, "title") ?? "Litos document";
        var blocks = new List<DocBlock>();
        if (o["blocks"] is JsonArray array)
            foreach (var node in array)
            {
                if (blocks.Count >= MaxBlocks) throw new MakeProblem($"A document can have at most {MaxBlocks} blocks.");
                if (node is JsonObject b) blocks.Add(Block(b, image));
                else if (node is JsonValue v) blocks.Add(new DocBlock(BlockKind.Paragraph) { Text = v.ToString() });
            }
        if (blocks.Count == 0 && Str(o, "text") is { } only) blocks.Add(new DocBlock(BlockKind.Paragraph) { Text = only });
        if (blocks.Count == 0) throw new MakeProblem("The document has no blocks.");
        return new DocumentSpec(format, name, Str(o, "title"), blocks);
    }

    static DocBlock Block(JsonObject b, Func<string, string?> image)
    {
        var kind = (Str(b, "type") ?? BlockKind.Paragraph).ToLowerInvariant().Replace(' ', '_') switch
        {
            "h" or "h1" or "h2" or "h3" or "title" => BlockKind.Heading,
            "list" or "bullet" => BlockKind.Bullets,
            "pagebreak" or "break" => BlockKind.PageBreak,
            "picture" or "photo" => BlockKind.Image,
            var k => k,
        };
        switch (kind)
        {
            case BlockKind.Heading:
                return new DocBlock(kind) { Text = Str(b, "text") ?? "", Level = Math.Clamp(Int(b, "level") ?? 1, 1, 3) };
            case BlockKind.Paragraph:
            case BlockKind.Notes:
                return new DocBlock(kind) { Text = Str(b, "text") ?? "" };
            case BlockKind.Bullets:
                return new DocBlock(kind) { Items = Strs(b["items"]), Numbered = b["numbered"] is JsonValue n && n.TryGetValue<bool>(out var yes) && yes };
            case BlockKind.Table:
            {
                var rows = new List<IReadOnlyList<Cell>>();
                if (b["rows"] is JsonArray rowArray)
                    foreach (var row in rowArray)
                    {
                        if (rows.Count >= MaxRows) throw new MakeProblem($"A table can have at most {MaxRows} rows.");
                        rows.Add(row is JsonArray cells ? [.. cells.Select(Cell.Of)]
                            : row is JsonObject named ? [.. named.Select(p => Cell.Of(p.Value))]
                            : [Cell.Of(row)]);
                    }
                var columns = Strs(b["columns"]);
                if (columns.Count == 0 && b["rows"] is JsonArray { Count: > 0 } r && r[0] is JsonObject first) columns = [.. first.Select(p => p.Key)];
                return new DocBlock(kind) { Columns = columns, Rows = rows, Name = Str(b, "name") };
            }
            case BlockKind.Chart:
                return new DocBlock(kind) { Chart = ChartOf(b) };
            case BlockKind.Image:
            {
                var file = Str(b, "file") ?? throw new MakeProblem("An image block needs 'file': the name of a shared photo or a made image.");
                return new DocBlock(kind) { Text = file, ImagePath = image(file) ?? throw new MakeProblem($"There's no image called \"{file}\" on the phone.") };
            }
            case BlockKind.PageBreak:
                return new DocBlock(kind);
            default:
                throw new MakeProblem($"Unknown block type \"{kind}\".");
        }
    }

    /// <summary>Reads a chart from the model's JSON (a chart block, or make_image's chart).</summary>
    public static ChartSpec ChartOf(JsonObject b)
    {
        var kind = (Str(b, "chart_type") ?? Str(b, "kind") ?? "bar").ToLowerInvariant();
        if (!ChartSpec.Kinds.Contains(kind)) throw new MakeProblem("'chart_type' must be bar, line or pie.");
        var labels = Strs(b["labels"]);
        var series = new List<ChartSeries>();
        if (b["series"] is JsonArray array)
            foreach (var s in array)
            {
                if (s is JsonObject so)
                    series.Add(new ChartSeries(Str(so, "name") ?? "", Numbers(so["values"])));
                else if (s is JsonArray values)
                    series.Add(new ChartSeries("", Numbers(values)));
            }
        else if (b["values"] is JsonArray values)
            series.Add(new ChartSeries("", Numbers(values)));
        if (series.Count == 0 || series.All(s => s.Values.Count == 0)) throw new MakeProblem("A chart needs 'series' with values.");
        if (labels.Count == 0) labels = [.. Enumerable.Range(1, series.Max(s => s.Values.Count)).Select(i => i.ToString(CultureInfo.InvariantCulture))];
        return new ChartSpec(kind, Str(b, "title"), labels, series);
    }

    static IReadOnlyList<double> Numbers(JsonNode? node) => node is JsonArray a
        ? [.. a.Select(v => v is JsonValue jv && jv.TryGetValue<double>(out var d) ? d
            : double.TryParse(v?.ToString().Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 0)]
        : [];

    static string? Str(JsonObject o, string name) => o[name] is JsonValue v && v.ToString() is { Length: > 0 } s && !string.IsNullOrWhiteSpace(s) ? s : null;

    static int? Int(JsonObject o, string name) => o[name] is not JsonValue v ? null
        : v.TryGetValue<double>(out var d) ? (int)d
        : int.TryParse(v.ToString(), out var i) ? i : null;

    static List<string> Strs(JsonNode? node) => node is JsonArray a ? [.. a.Select(v => v?.ToString() ?? "")]
        : node is JsonValue v ? [.. v.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
        : [];

    public static DocumentSpec Parse(JsonElement json, Func<string, string?> image) => Parse(JsonNode.Parse(json.GetRawText()), image);
}

/// <summary>A document that can't be made as asked; the model can fix it.</summary>
public sealed class MakeProblem(string message) : Exception(message);
