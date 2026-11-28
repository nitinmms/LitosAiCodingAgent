using System.Text;
using Litos.Agent.Messages;
using Litos.Agent.Providers;
using Litos.Agent.Streaming;
using Litos.Office;
using Litos.Office.Data;
using Litos.Office.Excel;
using Litos.Office.Learning;
using Litos.Office.Word;
using Litos.Office.Reports;

namespace Litos.Gui.Buzzies.Learning;

/// <summary>A Word example: the report as read, its data table (null when none could be chosen),
/// and the fields found in its text.</summary>
public sealed record WordExample(LoadedReport Report, ReportTable? Table, WordFields Fields);

/// <summary>
/// Everything learned from the two files before any model is involved. <see cref="Prompt"/>'s
/// shared payload is shown to the user before they agree to send it; when <see cref="CanLearn"/> is
/// false (a blocker), nothing is sent at all. For a Word example, <see cref="ExampleSheet"/> stands
/// for its data table (so summaries and file facts read the same), <see cref="Word"/> has the rest,
/// and there is no <see cref="Layout"/>: the template describes itself.
/// </summary>
public sealed record LearningAnalysis(
    LoadedInput Source,
    LoadedInput Example,
    LoadedSheet SourceSheet,
    LoadedSheet ExampleSheet,
    Table ExampleData,
    CellValue[]? ExampleTotal,
    CandidateSet Candidates,
    LearningPrompt.Built Prompt,
    byte[] Template,
    TemplateLayout? Layout,
    WordExample? Word = null)
{
    public bool CanLearn => Candidates.CanLearn;

    public ReportFormat Kind => Word is null ? ReportFormat.Excel : ReportFormat.Word;

    /// <summary>What the assembler needs for a filled report; null for Excel (or nothing to fill).</summary>
    public ReportShape? Shape => Word?.Table is { } table ? new ReportShape(Kind, table.Formats) : null;

    public IReadOnlyList<Finding> Findings => [.. SourceSheet.Findings, .. ExampleSheet.Findings];
}

/// <summary>
/// Learning by Example, end to end on the Gui side (design §3 SkillLearner): analyse the files
/// with no model, then — after the user agreed — one tool-less call to the taught Buzzy's model for
/// names, wording and questions, then assemble and replay. Shaped like WorkflowDrafter and
/// BuzzyProposer: one streamed request, a tolerant parse, a fallback that never dead-ends.
/// </summary>
public static class SkillLearner
{
    /// <summary>Reads, compares and infers. Throws <see cref="OfficeFileException"/> with a
    /// person-readable message when a file can't be used.</summary>
    public static LearningAnalysis Analyze(LoadedInput source, LoadedInput example, string? explanation, OfficeLimits? limits = null, CancellationToken ct = default)
    {
        if (source.Sha256 == example.Sha256)
            throw new OfficeFileException("same_file", "The original and the completed example are the same file. Pick the finished version as the example.");

        var sourceSheet = ExcelReader.Read(source.Bytes, source.FileName, null, limits, ct);
        if (IsWord(example.FileName))
            return AnalyzeWord(source, example, sourceSheet, explanation, limits, ct);
        var exampleSheet = ExcelReader.Read(example.Bytes, example.FileName, null, limits, ct);
        var (exampleData, exampleTotal) = ExampleTable.Split(exampleSheet.Table, exampleSheet.Style.HasTotalRow);

        ct.ThrowIfCancellationRequested();
        var candidates = CandidateInference.Infer(sourceSheet.Table, exampleData, exampleTotal);
        var prompt = LearningPrompt.Build(
            explanation,
            ExcelInspector.Summarize(sourceSheet.Table, sourceSheet.Style),
            ExcelInspector.Summarize(exampleSheet.Table, exampleSheet.Style),
            candidates);
        var (template, layout) = TemplateExtractor.Extract(example.Bytes, exampleSheet.Style);

        return new LearningAnalysis(source, example, sourceSheet, exampleSheet, exampleData, exampleTotal, candidates, prompt, template, layout);
    }

    public static bool IsWord(string fileName) => string.Equals(Path.GetExtension(fileName), ".docx", StringComparison.OrdinalIgnoreCase);

    /// <summary>A Word example (Word design §4): its data table plays the completed sheet's part in
    /// the same inference, the values in its text become field decisions, and the template is cut
    /// from it straight away, with a placeholder for every field.</summary>
    private static LearningAnalysis AnalyzeWord(LoadedInput source, LoadedInput example, LoadedSheet sourceSheet, string? explanation,
        OfficeLimits? limits, CancellationToken ct)
    {
        var report = WordReader.Read(example.Bytes, example.FileName, limits, ct);
        var (table, blocker) = ReportTables.ChooseDataTable(report, sourceSheet.Table.ColumnNames);
        var tableSheet = TableSheet(table, report, example);
        if (table is null)
        {
            var blocked = CandidateSet.Blocked([], blocker!);
            var prompt = LearningPrompt.Build(explanation, Summarize(sourceSheet), Summarize(tableSheet), blocked);
            return new LearningAnalysis(source, example, sourceSheet, tableSheet, tableSheet.Table, null, blocked, prompt, [], null,
                new WordExample(report, null, WordFields.None));
        }

        var (data, total) = ExampleTable.Split(table.Table, table.HasTotalRow);
        ct.ThrowIfCancellationRequested();
        var candidates = CandidateInference.Infer(sourceSheet.Table, data, total);
        var fields = FieldInference.Infer(candidates, report, table, sourceSheet.Table);
        candidates = candidates with { Slots = [.. candidates.Slots, .. fields.Slots], Notes = [.. candidates.Notes, .. fields.Notes] };
        var built = LearningPrompt.Build(explanation, Summarize(sourceSheet), Summarize(tableSheet), candidates);
        var template = candidates.CanLearn ? WordTemplateExtractor.Extract(example.Bytes, table, [.. fields.Found.Select(f => f.Span)]) : [];

        return new LearningAnalysis(source, example, sourceSheet, tableSheet, data, total, candidates, built, template, null,
            new WordExample(report, table, fields));
    }

    /// <summary>The Word data table as a sheet, for the summary and the file facts.</summary>
    private static LoadedSheet TableSheet(ReportTable? table, LoadedReport report, LoadedInput example)
    {
        var name = table is null ? "no table" : $"table {table.Index + 1}";
        var data = table?.Table ?? new Table([], []);
        var style = new SheetStyle(name, 1, 1, [], [], null, [], 0, false, table?.HasTotalRow ?? false);
        return new LoadedSheet(data, style, report.Findings, example.Sha256);
    }

    private static SheetSummary Summarize(LoadedSheet sheet) => ExcelInspector.Summarize(sheet.Table, sheet.Style);

    /// <summary>Asks the model for the draft (names, wording, choices, questions). Never throws for
    /// a model failure: a provider error or an unusable reply gives Litos's own draft with a note.
    /// Cancellation propagates, so the wizard can stop cleanly.</summary>
    public static async Task<LearningDraft> DraftAsync(LearningAnalysis analysis, IChatProvider provider, string model, CancellationToken ct)
    {
        if (!analysis.CanLearn)
            return LearningReply.Fallback(analysis.Candidates, analysis.Example.FileName);

        var text = new StringBuilder();
        try
        {
            await foreach (var evt in provider.StreamAsync(new ChatRequest([ChatMessage.User(analysis.Prompt.Prompt)], [], model), ct))
                if (evt is TextDelta delta)
                    text.Append(delta.Text);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return LearningReply.Fallback(analysis.Candidates, analysis.Example.FileName,
                $"The model couldn't be reached ({ex.Message}), so Litos used its own choices.");
        }

        return LearningReply.Parse(text.ToString(), analysis.Candidates, analysis.Example.FileName);
    }

    /// <summary>Builds the plan from the current choices and replays it on the original file.</summary>
    public static (AssembledPlan Plan, ReplayResult Replay) Assemble(LearningAnalysis analysis, IReadOnlyDictionary<string, string> selection, PlanNames names)
    {
        var assembled = PlanAssembler.Build(analysis.Candidates, selection, names, analysis.Shape);
        if (!assembled.Ok)
            return (assembled, new ReplayResult(false, assembled.Issues.Select(i => i.ToString()).ToList(), false));

        var replay = ReplayVerifier.Verify(assembled.Plan, analysis.SourceSheet.Table, analysis.ExampleData, analysis.ExampleTotal);
        if (analysis.Word is { } word && FieldInference.Replay(assembled.Plan, analysis.SourceSheet.Table, word.Fields.Found) is { Count: > 0 } fields)
            replay = new ReplayResult(false, [.. replay.Differences, .. fields], false);
        return (assembled, replay);
    }

    /// <summary>Default names for a new skill: the model's skill name, the source and example
    /// sheet names, and a dated report file name.</summary>
    public static PlanNames DefaultNames(LearningAnalysis analysis, LearningDraft draft) =>
        new(draft.SkillName,
            analysis.SourceSheet.Style.SheetName,
            analysis.ExampleSheet.Style.SheetName,
            $"{Sanitize(draft.Title)} {{date}}{(analysis.Kind == ReportFormat.Word ? ".docx" : ".xlsx")}");

    private static string Sanitize(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(title.Select(c => invalid.Contains(c) || c is '{' or '}' ? ' ' : c).ToArray()).Trim();
        if (cleaned.Length > 60)
            cleaned = cleaned[..60].Trim();
        return cleaned.Length == 0 ? "Report" : cleaned;
    }
}
