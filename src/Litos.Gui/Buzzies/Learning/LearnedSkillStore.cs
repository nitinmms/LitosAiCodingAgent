using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Litos.Gui.Buzzies.Workflows;
using Litos.Office;
using Litos.Office.Excel;
using Litos.Office.Learning;
using Litos.Office.Plan;

namespace Litos.Gui.Buzzies.Learning;

/// <summary>A file the skill was learned from, as recorded: never its contents.</summary>
public sealed record LearnedFileFacts(string FileName, string Sha256, string? Sheet, IReadOnlyList<string> Columns, int RowCount);

public sealed record LearnedApproval(
    string State,
    bool ReplayPassed,
    DateTimeOffset TestedAt,
    string TestInputSha256,
    string TestSummary,
    DateTimeOffset ApprovedAt);

/// <summary>manifest.json (design §3): what the skill is, what it was learned from (names, hashes
/// and shapes only), the hashes of the files a run executes, its approval, and which model saw
/// what.</summary>
public sealed record LearnedManifest(
    int SchemaVersion,
    string Skill,
    int Version,
    string Kind,
    DateTimeOffset CreatedAt,
    LearnedFileFacts Input,
    LearnedFileFacts Example,
    TemplateLayout? TemplateLayout,
    string TemplateSha256,
    string PlanSha256,
    string ValidationSha256,
    LearnedApproval Approval,
    string Model,
    bool DataSharedWithModel)
{
    public const string ExcelKind = "office-excel";
    public const string WordKind = "office-word";
    public const string PowerPointKind = "office-powerpoint";
    public const string ApprovedState = "Approved";

    /// <summary>What a plan's report is: a workbook, a Word document or a deck.</summary>
    public static string KindOf(WorkflowPlan plan) => plan.Steps.LastOrDefault() switch
    {
        WriteDocumentStep => WordKind,
        WritePresentationStep => PowerPointKind,
        _ => ExcelKind,
    };

    /// <summary>The stored template's file name for a kind, never taken from a file on disk.</summary>
    public static string TemplateFileOf(string kind) => kind switch
    {
        WordKind => PlanValidator.DocumentTemplateFileName,
        PowerPointKind => PlanValidator.PresentationTemplateFileName,
        _ => PlanValidator.TemplateFileName,
    };
}

/// <summary>A learned skill version ready to run.</summary>
/// <summary>A learned skill version ready to run. <paramref name="Layout"/> is set for an Excel report only.</summary>
public sealed record LearnedSkill(string Name, int Version, WorkflowPlan Plan, ValidationSpec Validation, byte[] Template, TemplateLayout? Layout, LearnedManifest Manifest);

/// <summary>The result of loading: a skill, or why it can't be run. Both null means the version
/// exists but isn't a learned skill (an ordinary "Remember this workflow" skill).</summary>
public sealed record LearnedSkillLoad(LearnedSkill? Skill, string? Error)
{
    public static LearnedSkillLoad NotLearned { get; } = new(null, null);
}

/// <summary>What the wizard hands over to be saved.</summary>
public sealed record LearnedSkillDraft(
    string Name,
    string Description,
    string Objective,
    IReadOnlyList<string> Assumptions,
    WorkflowPlan Plan,
    ValidationSpec Validation,
    byte[] Template,
    TemplateLayout? Layout,
    LearnedFileFacts Input,
    LearnedFileFacts Example,
    string Model,
    string SharedPayload,
    DateTimeOffset TestedAt,
    string TestInputSha256,
    string TestSummary,
    DemonstrationEvidence? Evidence = null);

/// <summary>
/// Storage for learned skills: Excel, Word or PowerPoint reports (design §3 LearnedSkillStore). A learned skill is an ordinary
/// versioned workflow skill — SKILL.md and versions/vN.md, written by <see cref="WorkflowStore"/>,
/// so routine pinning and the skill catalogue work unchanged — plus a sidecar folder versions/vN/
/// with what a run executes. The sidecar is written first, under the version number WorkflowStore
/// will give, so a half-finished save never leaves a selectable version. Loading checks the
/// manifest's hashes, so a plan edited after approval is refused rather than run.
/// </summary>
public sealed class LearnedSkillStore(BuzzyStore store)
{
    public const string PlanFile = "workflow.json";
    public const string ValidationFile = "validation.json";
    public const string ManifestFile = "manifest.json";
    public const string SharedFile = "shared-with-model.txt";

    /// <summary>What screenshots showed when the skill was taught (Watching design §2 decision 6);
    /// written only when there were screenshots, and never read to run the skill.</summary>
    public const string ObservationsFile = "observations.json";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly WorkflowStore _workflows = new(store);

    public string SidecarOf(string buzzyId, string name, int version) =>
        Path.Combine(_workflows.FolderOf(buzzyId, name), "versions", $"v{version}");

    public WorkflowVersion Save(string buzzyId, LearnedSkillDraft draft, DateTimeOffset now)
    {
        if (!WorkflowStore.IsValidName(draft.Name))
            throw new ArgumentException($"'{draft.Name}' isn't a valid skill name.", nameof(draft));

        var next = _workflows.LatestVersion(buzzyId, draft.Name) + 1;
        var plan = draft.Plan with { SkillId = draft.Name, Version = next };
        var issues = PlanValidator.Validate(plan);
        if (issues.Count > 0)
            throw new InvalidOperationException($"The plan isn't valid: {issues[0]}");

        var kind = LearnedManifest.KindOf(plan);
        if (kind == LearnedManifest.ExcelKind && draft.Layout is null)
            throw new InvalidOperationException("An Excel report needs its template's layout.");

        var planJson = PlanJson.Serialize(plan);
        var validationJson = PlanJson.Serialize(draft.Validation);
        var manifest = new LearnedManifest(1, draft.Name, next, kind, now,
            draft.Input, draft.Example, draft.Layout, Hash(draft.Template), Hash(Utf8NoBom.GetBytes(planJson)), Hash(Utf8NoBom.GetBytes(validationJson)),
            new LearnedApproval(LearnedManifest.ApprovedState, true, draft.TestedAt, draft.TestInputSha256, draft.TestSummary, now),
            draft.Model, true);

        var sidecar = SidecarOf(buzzyId, draft.Name, next);
        var staging = Path.Combine(Path.GetDirectoryName(sidecar)!, $".v{next}.tmp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            File.WriteAllText(Path.Combine(staging, PlanFile), planJson, Utf8NoBom);
            File.WriteAllText(Path.Combine(staging, ValidationFile), validationJson, Utf8NoBom);
            File.WriteAllBytes(Path.Combine(staging, LearnedManifest.TemplateFileOf(kind)), draft.Template);
            File.WriteAllText(Path.Combine(staging, ManifestFile), JsonSerializer.Serialize(manifest, ManifestJson), Utf8NoBom);
            File.WriteAllText(Path.Combine(staging, SharedFile), draft.SharedPayload, Utf8NoBom);
            if (draft.Evidence is { } evidence)
                File.WriteAllText(Path.Combine(staging, ObservationsFile), evidence.ToJson(), Utf8NoBom);
            if (Directory.Exists(sidecar))
                BuzzyStore.DeleteTreeWithoutFollowingLinks(sidecar);
            Directory.Move(staging, sidecar);
        }
        catch
        {
            if (Directory.Exists(staging))
                BuzzyStore.DeleteTreeWithoutFollowingLinks(staging);
            throw;
        }

        WorkflowVersion saved;
        try
        {
            saved = _workflows.Save(buzzyId, draft.Name, draft.Description, SkillMarkdown.For(plan, draft.Objective, draft.Assumptions), now);
        }
        catch
        {
            BuzzyStore.DeleteTreeWithoutFollowingLinks(sidecar);
            throw;
        }

        if (saved.Version != next)
        {
            BuzzyStore.DeleteTreeWithoutFollowingLinks(sidecar);
            throw new InvalidOperationException($"Another version of {draft.Name} was saved at the same time; try again.");
        }
        return saved;
    }

    /// <summary>Whether this version has a learned sidecar at all (cheap, no verification).</summary>
    public bool IsLearned(string buzzyId, string name, int version) =>
        WorkflowStore.IsValidName(name) && version >= 1 && File.Exists(Path.Combine(SidecarOf(buzzyId, name, version), PlanFile));

    /// <summary>Loads and verifies a version. Every failure is a sentence that says the skill must be
    /// taught or approved again; nothing half-verified is ever returned.</summary>
    public LearnedSkillLoad Load(string buzzyId, string name, int version)
    {
        if (!IsLearned(buzzyId, name, version))
            return LearnedSkillLoad.NotLearned;

        var folder = SidecarOf(buzzyId, name, version);
        string Refuse(string why) => $"The learned skill \"{name}\" (version {version}) can't run: {why} Teach it again, or pin the routine to another version.";
        try
        {
            var manifestPath = Path.Combine(folder, ManifestFile);
            if (!File.Exists(manifestPath) || !File.Exists(Path.Combine(folder, ValidationFile)))
                return new LearnedSkillLoad(null, Refuse("some of its files are missing."));

            var manifest = JsonSerializer.Deserialize<LearnedManifest>(File.ReadAllText(manifestPath), ManifestJson);
            if (manifest is null || manifest.Skill != name || manifest.Version != version
                || manifest.Kind is not (LearnedManifest.ExcelKind or LearnedManifest.WordKind or LearnedManifest.PowerPointKind)
                || (manifest.Kind == LearnedManifest.ExcelKind && manifest.TemplateLayout is null))
                return new LearnedSkillLoad(null, Refuse("its manifest doesn't describe this version."));
            var templatePath = Path.Combine(folder, LearnedManifest.TemplateFileOf(manifest.Kind));
            if (!File.Exists(templatePath))
                return new LearnedSkillLoad(null, Refuse("some of its files are missing."));
            if (manifest.Approval?.State != LearnedManifest.ApprovedState)
                return new LearnedSkillLoad(null, Refuse("it was never approved."));

            var planBytes = File.ReadAllBytes(Path.Combine(folder, PlanFile));
            var validationBytes = File.ReadAllBytes(Path.Combine(folder, ValidationFile));
            var template = File.ReadAllBytes(templatePath);
            if (Hash(planBytes) != manifest.PlanSha256 || Hash(validationBytes) != manifest.ValidationSha256 || Hash(template) != manifest.TemplateSha256)
                return new LearnedSkillLoad(null, Refuse("its approval no longer holds, because its files were changed after it was approved."));

            if (!PlanJson.TryParse(Encoding.UTF8.GetString(planBytes), out WorkflowPlan? plan, out var planError))
                return new LearnedSkillLoad(null, Refuse(planError!));
            if (!PlanJson.TryParse(Encoding.UTF8.GetString(validationBytes), out ValidationSpec? validation, out var validationError))
                return new LearnedSkillLoad(null, Refuse(validationError!));
            var issues = PlanValidator.Validate(plan!);
            if (issues.Count > 0 || plan!.SkillId != name || plan.Version != version)
                return new LearnedSkillLoad(null, Refuse(issues.Count > 0 ? $"its plan isn't valid ({issues[0]})." : "its plan names a different skill."));
            if (LearnedManifest.KindOf(plan) != manifest.Kind)
                return new LearnedSkillLoad(null, Refuse("its plan writes a different kind of report than its manifest says."));

            return new LearnedSkillLoad(new LearnedSkill(name, version, plan, validation!, template, manifest.TemplateLayout, manifest), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new LearnedSkillLoad(null, Refuse($"its files couldn't be read ({ex.Message})."));
        }
    }

    /// <summary>The newest version that is a learned skill, or null.</summary>
    public int? LatestLearnedVersion(string buzzyId, string name)
    {
        for (var v = _workflows.LatestVersion(buzzyId, name); v >= 1; v--)
            if (IsLearned(buzzyId, name, v))
                return v;
        return null;
    }

    /// <summary>Every skill of this Buzzy that has a learned version, at its newest learned version
    /// (which can be older than the skill's newest version when it was later saved some other way).
    /// Unverified: <see cref="Load"/> still refuses a tampered one when it is run.</summary>
    public IReadOnlyList<WorkflowSummary> ListLearned(string buzzyId) =>
        [.. _workflows.List(buzzyId)
            .Select(w => (Summary: w, Learned: LatestLearnedVersion(buzzyId, w.Name)))
            .Where(w => w.Learned is not null)
            .Select(w => w.Summary with { LatestVersion = w.Learned!.Value })];

    /// <summary>"Forget this skill": the whole skill folder, every version, its template and its
    /// record of what was shared (spec §11 delete learning data).</summary>
    public void Delete(string buzzyId, string name)
    {
        if (!WorkflowStore.IsValidName(name))
            return;
        var folder = _workflows.FolderOf(buzzyId, name);
        if (Directory.Exists(folder))
            BuzzyStore.DeleteTreeWithoutFollowingLinks(folder);
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

/// <summary>
/// SKILL.md for a learned skill: the human-readable procedure, generated from the plan (spec §8:
/// "SKILL.md is the human-readable procedure; workflow.json is the executable plan"). The rules
/// come from the plan, never from the model; the model's words appear only as the objective and
/// the assumptions, both already cleaned. Column names, values and sheet names come from cells, so
/// each is written as one cleaned, quoted line (<see cref="Q"/>): the Buzzy's model reads this file,
/// and a cell must never be able to add a heading or an instruction to it (design §7).
/// </summary>
public static class SkillMarkdown
{
    public const int MaxQuotedChars = 80;

    public static string For(WorkflowPlan plan, string objective, IReadOnlyList<string> assumptions)
    {
        var text = new StringBuilder();
        text.Append("Learned Excel workflow. Litos runs it with fixed, checked rules; don't reproduce it by hand or with other tools.\n\n");
        text.Append("## Objective\n").Append(OneLine(objective, 500)).Append("\n\n");

        var input = plan.Inputs[0];
        text.Append("## Inputs\n- One .xlsx workbook")
            .Append(input.Sheet is null ? "" : $" (sheet {Q(input.Sheet)}, or its only sheet with data)")
            .Append(" with the columns: ").Append(List(input.RequiredColumns)).Append(".\n\n");

        text.Append("## Rules\n");
        var n = 1;
        foreach (var step in plan.Steps)
            text.Append(n++.ToString(CultureInfo.InvariantCulture)).Append(". ").Append(Describe(step)).Append('\n');

        text.Append("\n## Output\n- A new workbook named ").Append(Q(plan.Output.FileNamePattern))
            .Append(", formatted like the example. Existing files are never replaced.\n\n");
        text.Append("## Validation\n- Every column the rules need is present.\n- Included + excluded rows = rows in the file.\n")
            .Append("- Totals are recomputed independently and must match.\n- A value the skill wasn't taught about stops the run.\n")
            .Append("- Nothing is published if any check fails; the input is never changed.\n");
        if (assumptions.Count > 0)
        {
            text.Append("\n## Assumptions\n");
            foreach (var assumption in assumptions)
                text.Append("- ").Append(OneLine(assumption, 200)).Append('\n');
        }
        text.Append("\n## Limitations\n- One plain table per sheet; formulas in the example become values; charts and conditional formatting are not reproduced.\n");
        return text.ToString();
    }

    /// <summary>Text from a file, as one quoted line: no newlines or control characters, no
    /// marker characters, at most <see cref="MaxQuotedChars"/>, and its own quotes made typographic so
    /// it can't end the quote early.</summary>
    public static string Q(string? text) =>
        "\"" + UntrustedText.Sanitize(text, MaxQuotedChars).Replace('"', '\u201D') + "\"";

    private static string OneLine(string text, int max) => UntrustedText.Sanitize(text, max);

    private static string List(IEnumerable<string> items) => string.Join(", ", items.Select(Q));

    internal static string Describe(StepSpec step) => step switch
    {
        FilterStep f => f.Operator switch
        {
            FilterOperator.Equals => $"Keep only rows where {Q(f.Column)} is {Q(f.Value)}.",
            FilterOperator.NotEquals => $"Leave out rows where {Q(f.Column)} is {Q(f.Value)}.",
            FilterOperator.In => $"Keep only rows where {Q(f.Column)} is one of: {List(f.Values ?? [])}.",
            FilterOperator.NotIn => $"Leave out rows where {Q(f.Column)} is any of: {List(f.Values ?? [])}.",
            FilterOperator.Gt => $"Keep only rows where {Q(f.Column)} is more than {Q(f.Value)}.",
            FilterOperator.Gte => $"Keep only rows where {Q(f.Column)} is {Q(f.Value)} or more.",
            FilterOperator.Lt => $"Keep only rows where {Q(f.Column)} is less than {Q(f.Value)}.",
            _ => $"Keep only rows where {Q(f.Column)} is {Q(f.Value)} or less.",
        },
        GroupAggregateStep g => $"Group by {List(g.GroupBy)} and work out "
            + string.Join("; ", g.Aggregates.Select(a => $"{Q(a.As)} = {Aggregate(a)}")) + ".",
        SortStep s => "Sort by " + string.Join(", then ", s.Keys.Select(k => $"{Q(k.Column)} {(k.Direction == SortDirection.Ascending ? "ascending" : "descending")}")) + ".",
        DerivedColumnStep d => $"Work out {Q(d.Name)} ({d.Expr.Fn.ToString().ToLowerInvariant()}).",
        WriteWorkbookStep w => $"Write {List(w.Columns.Select(c => c.As))} to the sheet {Q(w.Sheet)}"
            + (w.IncludeGrandTotal ? $" with a {Q(w.GrandTotalLabel ?? "Grand Total")} row." : "."),
        WriteDocumentStep d => Filled("Write the Word report", d),
        WritePresentationStep p => Filled("Write the PowerPoint deck", p),
        _ => "Unknown step.",
    };

    private static string Filled(string what, WriteFilledStep step) =>
        $"{what}: one row of its table per result row ({List(step.Columns.Select(c => c.As))})"
        + (step.IncludeGrandTotal ? $" and a {Q(step.GrandTotalLabel ?? "Grand Total")} row" : "")
        + (step.Fields.Count == 0 ? "." : "; in its text, " + string.Join("; ", step.Fields.Select(f => $"{f.Id} is {Field(f.Source)}")) + ".");

    /// <summary>Where a field's value comes from, with every name from the files quoted.</summary>
    private static string Field(ScalarSource source) => source.Kind switch
    {
        ScalarKind.GrandTotal => $"the total of {Q(source.Column)}",
        ScalarKind.OutputRowCount => "the number of rows in the report",
        ScalarKind.IncludedRows => "the number of rows kept",
        ScalarKind.ExcludedRows => "the number of rows left out",
        ScalarKind.SourceRows => "the number of rows in the original file",
        ScalarKind.ColumnMax => $"the largest {Q(source.Column)}",
        ScalarKind.ColumnMin => $"the smallest {Q(source.Column)}",
        ScalarKind.RunDate => "the day the report is made",
        ScalarKind.RunMonth => "the month the report is made",
        ScalarKind.PreviousMonth => "the month before the report is made",
        ScalarKind.Fixed => $"always {Q(source.Text)}",
        _ => "unknown",
    };

    private static string Aggregate(AggregateSpec a) => a.Function switch
    {
        AggregateFunction.Sum => $"the total of {Q(a.Column)}",
        AggregateFunction.Avg => $"the average of {Q(a.Column)}",
        AggregateFunction.Max => $"the largest {Q(a.Column)}",
        AggregateFunction.Min => $"the smallest {Q(a.Column)}",
        _ => "the number of rows",
    };
}
