using System.Text;
using Litos.Agent.Messages;
using Litos.Agent.Providers;
using Litos.Agent.Streaming;
using Litos.Office;
using Litos.Office.Data;
using Litos.Office.Excel;
using Litos.Office.Learning;

namespace Litos.Gui.Buzzies.Learning;

/// <summary>
/// Everything learned from the two files before any model is involved. <see cref="Prompt"/>'s
/// shared payload is shown to the user before they agree to send it; when <see cref="CanLearn"/> is
/// false (a blocker), nothing is sent at all.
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
    TemplateLayout Layout)
{
    public bool CanLearn => Candidates.CanLearn;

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
        var assembled = PlanAssembler.Build(analysis.Candidates, selection, names);
        var replay = assembled.Ok
            ? ReplayVerifier.Verify(assembled.Plan, analysis.SourceSheet.Table, analysis.ExampleData, analysis.ExampleTotal)
            : new ReplayResult(false, assembled.Issues.Select(i => i.ToString()).ToList(), false);
        return (assembled, replay);
    }

    /// <summary>Default names for a new skill: the model's skill name, the source and example
    /// sheet names, and a dated report file name.</summary>
    public static PlanNames DefaultNames(LearningAnalysis analysis, LearningDraft draft) =>
        new(draft.SkillName,
            analysis.SourceSheet.Style.SheetName,
            analysis.ExampleSheet.Style.SheetName,
            $"{Sanitize(draft.Title)} {{date}}.xlsx");

    private static string Sanitize(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(title.Select(c => invalid.Contains(c) || c is '{' or '}' ? ' ' : c).ToArray()).Trim();
        if (cleaned.Length > 60)
            cleaned = cleaned[..60].Trim();
        return cleaned.Length == 0 ? "Report" : cleaned;
    }
}
