using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Runtime;
using Litos.Agent.Tools;
using Litos.VoiceDrive.Agent.Tools;
using Litos.VoiceDrive.Core.Link;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>What the making tools share: where made files go, the shared files to draw on, and the picture provider.</summary>
public sealed class MakingContext(MadeFiles files, Func<IReadOnlyList<SharedFile>> shared, ImageGenerator images)
{
    static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".heic", ".heif"];

    public MadeFiles Files { get; } = files;
    public ImageGenerator Images { get; } = images;
    public IReadOnlyList<SharedFile> Shared => shared();

    /// <summary>A shared file's own path on the phone, by its name or words from it.</summary>
    public string? SharedPath(string name)
    {
        var all = shared().Where(f => f.LocalPath is { } p && File.Exists(p)).ToList();
        var exact = all.FirstOrDefault(f => string.Equals(f.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact.LocalPath;
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return all.FirstOrDefault(f => words.All(w => f.Name.Contains(w, StringComparison.OrdinalIgnoreCase)))?.LocalPath;
    }

    /// <summary>An image to put in a document: one Litos made, or a photo the driver shared.</summary>
    public string? ImagePath(string name)
    {
        if (Files.Find(name) is { } made && IsImage(made)) return made;
        return SharedPath(name) is { } path && IsImage(path) ? path : null;
    }

    static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Makes the document and hands it to the app; the answer is for the model.</summary>
    public async Task<string> MakeAsync(DocumentSpec spec, CancellationToken ct)
    {
        var made = DocumentMaker.Make(spec, Files);
        var where = await Files.PublishAsync(made, ct);
        return $"Made \"{made.Name}\" ({made.What}). {where}";
    }

    /// <summary>Saves a picture's bytes as a made image and hands it to the app.</summary>
    public async Task<(MadeFile File, string Where)> SaveImageAsync(string name, byte[] bytes, CancellationToken ct)
    {
        var png = bytes.Length > 4 && bytes[0] == 0x89 && bytes[1] == 0x50;
        var path = Files.NewPath(name, png ? ".png" : ".jpg");
        await File.WriteAllBytesAsync(path, bytes, ct);
        var made = new MadeFile(Path.GetFileName(path), path, "picture");
        return (made, await Files.PublishAsync(made, ct));
    }

    public IReadOnlyList<ITool> Tools() => [new MakeDocumentTool(this), new MakeImageTool(this), new RunScriptTool(this)];
}

/// <summary>make_document: a PDF, Word, Excel, PowerPoint, CSV, Markdown or text file from blocks of content.</summary>
public sealed class MakeDocumentTool(MakingContext context) : PhoneTool("make_document",
    "Makes a file for the driver on their phone: pdf, docx (Word), xlsx (Excel), pptx (PowerPoint), csv, md or txt. Give the content as "
    + "blocks: headings, paragraphs, bullets, tables (numbers as numbers), charts (bar, line, pie) and images (photos the driver shared "
    + "or pictures from make_image, by name). It is saved to the phone's Downloads/Litos folder and the driver gets a notification to open it. "
    + "Hindi text is fine. Write the content in full; the driver can't see it until it's made.", DocumentSpec.Schema)
{
    protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
    {
        try
        {
            var spec = DocumentSpec.Parse(args.Element, context.ImagePath);
            return ToolResult.Ok(await context.MakeAsync(spec, ct));
        }
        catch (MakeProblem problem)
        {
            throw new ToolProblem(problem.Message);
        }
    }
}

/// <summary>make_image: a chart as a PNG, or a picture drawn by the user's AI provider.</summary>
public sealed class MakeImageTool(MakingContext context) : PhoneTool("make_image",
    "Makes an image file on the driver's phone: a chart (bar, line or pie) from numbers, or a picture drawn from a description by the user's "
    + "AI provider (needs a Gemini, OpenAI or OpenRouter key). It is saved to Downloads/Litos with a notification, and its name can be used "
    + "as an image block in make_document.",
    new
    {
        type = "object",
        properties = new
        {
            kind = new { type = "string", @enum = new[] { "chart", "picture" } },
            file_name = new { type = "string" },
            prompt = new { type = "string", description = "picture: what to draw, in detail" },
            chart_type = new { type = "string", @enum = ChartSpec.Kinds },
            title = new { type = "string" },
            labels = new { type = "array", items = new { type = "string" } },
            series = new
            {
                type = "array",
                items = new { type = "object", properties = new { name = new { type = "string" }, values = new { type = "array", items = new { type = "number" } } } },
            },
        },
        required = new[] { "kind" },
    })
{
    protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
    {
        try
        {
            var kind = args.Str("kind")?.ToLowerInvariant() ?? (args.Str("prompt") is null ? "chart" : "picture");
            byte[] bytes;
            string name;
            if (kind == "chart")
            {
                var chart = DocumentSpec.ChartOf(JsonNode.Parse(args.Element.GetRawText())!.AsObject());
                bytes = ChartDrawer.Png(chart);
                name = args.Str("file_name") ?? chart.Title ?? "Chart";
            }
            else
            {
                var prompt = args.Required("prompt");
                bytes = await context.Images.DrawAsync(prompt, ct);
                name = args.Str("file_name") ?? (prompt.Length > 40 ? prompt[..40] : prompt);
            }
            var (made, where) = await context.SaveImageAsync(name, bytes, ct);
            return ToolResult.Ok($"Made the image \"{made.Name}\". {where}");
        }
        catch (MakeProblem problem)
        {
            throw new ToolProblem(problem.Message);
        }
    }
}

/// <summary>
/// run_script: JavaScript run in Jint (BSD), inside the app, for working on data: sums, sorting, grouping, then making
/// files from the results. No network, no files beyond the helpers, and limits on time, memory and steps (§4.6).
/// </summary>
public sealed class RunScriptTool(MakingContext context) : PhoneTool("run_script",
    "Runs JavaScript on the phone for working with data: calculations, sorting, grouping, totals, then files from the results. "
    + "Helpers: print(...) (what you get back), files() (the driver's shared files: [{name, kind}]), readText(name), "
    + "readTable(name, sheet?) (a shared xlsx or csv as an array of rows, the header row first, numbers as numbers), "
    + "makeDocument(doc) (the same object as make_document; returns the file's name), makeChart(chart) (a PNG from "
    + "{chart_type, title, labels, series}; returns its name). No network, no require/import. Runs for at most 20 seconds.",
    new { type = "object", properties = new { script = new { type = "string" } }, required = new[] { "script" } })
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    public const int MaxOutput = 20_000;
    public const long MaxMemory = 96L * 1024 * 1024;

    const string Prelude = """
        function makeDocument(doc) { return __make(JSON.stringify(doc)); }
        function makeChart(chart) { return __chart(JSON.stringify(chart)); }
        function readTable(name, sheet) { return JSON.parse(__table(String(name), sheet == null ? null : String(sheet))); }
        function readText(name) { return __text(String(name)); }
        function files() { return JSON.parse(__files()); }
        var console = { log: print, info: print, warn: print, error: print };
        """;

    protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
    {
        var script = args.Required("script");
        var output = new StringBuilder();
        var made = new List<MadeFile>();
        string? failure = null;
        await Task.Run(() =>
        {
            var engine = new Engine(o => o
                .Strict(false)
                .TimeoutInterval(Timeout)
                .LimitMemory(MaxMemory)
                .MaxStatements(20_000_000)
                .LimitRecursion(256)
                .MaxArraySize(2_000_000)
                .CancellationToken(ct)
                .LocalTimeZone(TimeZoneInfo.Local)
                .Culture(CultureInfo.InvariantCulture)
                .CatchClrExceptions(e => e is MakeProblem or JsonException));
            engine.SetValue("print", new Jint.Runtime.Interop.ClrFunction(engine, "print", (_, values) =>
            {
                if (output.Length <= MaxOutput)
                    output.AppendLine(string.Join(" ", values.Select(v => v.IsString() ? v.AsString() : v.IsObject() ? Stringify(engine, v) : v.ToString())));
                return Jint.Native.JsValue.Undefined;
            }));
            engine.SetValue("__make", new Func<string, string>(json =>
            {
                var file = DocumentMaker.Make(DocumentSpec.Parse(JsonNode.Parse(json), context.ImagePath), context.Files);
                made.Add(file);
                return file.Name;
            }));
            engine.SetValue("__chart", new Func<string, string>(json =>
            {
                var chart = DocumentSpec.ChartOf(JsonNode.Parse(json)?.AsObject() ?? throw new MakeProblem("makeChart needs an object."));
                var path = context.Files.NewPath(chart.Title ?? "Chart", ".png");
                File.WriteAllBytes(path, ChartDrawer.Png(chart));
                var file = new MadeFile(Path.GetFileName(path), path, "chart");
                made.Add(file);
                return file.Name;
            }));
            engine.SetValue("__table", new Func<string, string?, string>((name, sheet) =>
                JsonSerializer.Serialize(TableReader.Read(context.SharedPath(name) ?? throw new MakeProblem($"No shared file is called \"{name}\"."), sheet))));
            engine.SetValue("__text", new Func<string, string>(name =>
                SharedFilesTool.Find(context.Shared, name) is { } file && SharedFilesTool.TextOf(file) is { } text ? text
                    : throw new MakeProblem($"No shared file called \"{name}\" has text.")));
            engine.SetValue("__files", new Func<string>(() => JsonSerializer.Serialize(context.Shared.Select(f => new
            {
                name = f.Name,
                kind = Path.GetExtension(f.Name).TrimStart('.').ToLowerInvariant(),
                ready = f.Status == SharedFileStatus.Ready,
            }))));
            try
            {
                engine.Execute(Prelude);
                var result = engine.Evaluate(script);
                if (!result.IsUndefined() && !result.IsNull() && output.Length == 0) output.AppendLine(result.IsObject() ? Stringify(engine, result) : result.ToString());
            }
            catch (JavaScriptException js)
            {
                failure = $"The script failed at line {js.Location.Start.Line}: {js.Message}";
            }
            catch (ExecutionCanceledException)
            {
                failure = "The script was stopped.";
            }
            catch (TimeoutException)
            {
                failure = $"The script ran for more than {Timeout.TotalSeconds:0} seconds and was stopped.";
            }
            catch (MemoryLimitExceededException)
            {
                failure = "The script used too much memory and was stopped.";
            }
            catch (StatementsCountOverflowException)
            {
                failure = "The script took too many steps and was stopped.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException) // a syntax error, a helper's problem, too deep recursion
            {
                failure = "The script failed: " + ex.Message;
            }
        }, ct);

        var answer = new StringBuilder();
        if (output.Length > 0) answer.Append(output.Length > MaxOutput ? output.ToString(0, MaxOutput) + "\n(output cut short)" : output.ToString().TrimEnd()).Append('\n');
        foreach (var file in made) answer.Append($"Made \"{file.Name}\" ({file.What}). ").Append(await context.Files.PublishAsync(file, ct)).Append('\n');
        if (failure is not null) answer.Append(failure);
        var text = answer.Length == 0 ? "The script ran and printed nothing." : answer.ToString().TrimEnd();
        return failure is not null && made.Count == 0 ? ToolResult.Error(text) : ToolResult.Ok(text);
    }

    static string Stringify(Engine engine, Jint.Native.JsValue value)
    {
        try
        {
            return new Jint.Native.Json.JsonSerializer(engine).Serialize(value).ToString();
        }
        catch (JavaScriptException)
        {
            return value.ToString();
        }
    }
}
