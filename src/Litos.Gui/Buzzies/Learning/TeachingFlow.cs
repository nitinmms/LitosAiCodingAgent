using System.Globalization;
using Litos.Agent.Providers;
using Litos.Gui.Buzzies.Learning.Watching;
using Litos.Gui.Buzzies.Workflows;
using Litos.Office;
using Litos.Office.Exec;
using Litos.Office.Learning;
using Litos.Office.Plan;

namespace Litos.Gui.Buzzies.Learning;

/// <summary>Where a teaching session is (design §3 TeachingFlow lifecycle). Unsupported and the
/// two Failed states are the "Not learned yet" ones: nothing can be saved from them.</summary>
public enum TeachingState
{
    /// <summary>A blocker: Litos can't learn these files at all, and no model was asked.</summary>
    Unsupported,

    /// <summary>The examples fit more than one rule and the user hasn't said which one they meant.</summary>
    NeedsClarification,

    /// <summary>The rules don't reproduce the example (or the names make an invalid plan).</summary>
    ReplayFailed,

    /// <summary>The rules reproduce the example; next, a test on a file the skill hasn't seen.</summary>
    ReplayPassed,

    TestFailed,
    TestPassed,

    /// <summary>Saved. Nothing else changes after this.</summary>
    Approved,
}

/// <summary>The names the user can edit on the review page.</summary>
public enum TeachingName { SkillName, OutputSheet, FileNamePattern }

/// <summary>A question the user has to answer, phrased by the model if it wrote one for this
/// decision, with the options Litos computed for it. <paramref name="SuggestedId"/> is the option
/// preselected for the user to confirm, and <paramref name="Seen"/> what a screenshot showed about
/// it (Watching design §2 decision 7): neither ever answers the question.</summary>
public sealed record TeachingQuestion(string SlotId, string Text, IReadOnlyList<Candidate> Options, string? Answer,
    string SuggestedId = "", string? Seen = null)
{
    public bool Answered => Answer is not null;
}

/// <summary>A test run on a fresh file, and which file it was (by hash only).</summary>
public sealed record TeachingTest(RunResult Result, string InputFileName, string InputSha256, DateTimeOffset TestedAt)
{
    public bool Passed => Result.Succeeded && !Result.Report.HasFailures;
}

/// <summary>
/// The Teach Buzzy wizard's logic, with no Avalonia in it (design §3 TeachingFlow), so every rule
/// the window relies on is unit-tested: questions must be answered, the rules must replay the
/// example, a fresh file must pass a test, and the user must say they checked the output, before
/// anything can be saved. Any change to a choice or a name re-assembles and re-replays the plan
/// and throws away an earlier test, because that test was of a different plan.
/// </summary>
public sealed class TeachingFlow
{
    private readonly CandidateSet _original;
    private readonly Dictionary<string, string> _selection;
    private readonly HashSet<string> _answered = new(StringComparer.Ordinal);
    private readonly Dictionary<TeachingName, string> _nameText = [];
    private readonly Dictionary<TeachingName, string> _nameErrors = [];
    private CandidateSet _candidates;
    private PlanNames _names;
    private bool _outputChecked;

    private TeachingFlow(LearningAnalysis analysis, LearningDraft draft, string model, DemonstrationEvidence? evidence = null)
    {
        Analysis = analysis;
        Draft = draft;
        Model = model;
        Evidence = evidence;
        _original = analysis.Candidates;
        _candidates = _original;
        _selection = new Dictionary<string, string>(draft.Selection, StringComparer.Ordinal);
        if (_original.CanLearn && FilterSlotId(_original) is { } filterSlot && _selection.TryGetValue(filterSlot, out var filterId)
            && filterId != _original.Slot(filterSlot)!.PreferredId)
        {
            // Another row rule rebuilds each number's options under new ids, so a calculation the
            // model picked among the old ones would now name something else: Litos's own pick for
            // the new rows is used instead.
            _candidates = _original.WithFilter(filterId);
            foreach (var aggregate in _candidates.Slots.Where(s => s.Kind == SlotKind.Aggregate))
                _selection.Remove(aggregate.SlotId);
        }

        _names = analysis.CanLearn ? SkillLearner.DefaultNames(analysis, draft) : new PlanNames(draft.SkillName, null, "Report", "Report {date}.xlsx");
        _nameText[TeachingName.SkillName] = _names.SkillId;
        _nameText[TeachingName.OutputSheet] = _names.OutputSheet;
        _nameText[TeachingName.FileNamePattern] = _names.FileNamePattern;
        Reassemble();
    }

    /// <summary>Asks the model for its draft (or uses Litos's own when the files can't be learned
    /// or the model fails) and builds the first plan. Cancellation propagates and leaves nothing
    /// behind: a flow only exists once this returns.</summary>
    public static Task<TeachingFlow> LearnAsync(LearningAnalysis analysis, IChatProvider provider, string model, CancellationToken ct) =>
        LearnAsync(analysis, provider, model, null, ct);

    /// <summary>The same, with screenshots of the user doing the task (Watching design §3): the
    /// Buzzy's model reads them first, and what it saw goes into the learning prompt as evidence.
    /// Files Litos can't learn send nothing, screenshots included.</summary>
    public static async Task<TeachingFlow> LearnAsync(LearningAnalysis analysis, IChatProvider provider, string model,
        IReadOnlyList<DemonstrationFrame>? frames, CancellationToken ct, IProgress<(int Batch, int Batches)>? progress = null)
    {
        DemonstrationEvidence? evidence = null;
        if (frames is { Count: > 0 } && analysis.CanLearn)
        {
            evidence = await ScreenshotAnalyzer.AnalyzeAsync(frames, provider, model, ct, progress);
            analysis = analysis with { Prompt = analysis.Prompt.WithObservations(evidence) };
        }
        var draft = await SkillLearner.DraftAsync(analysis, provider, model, ct);
        return new TeachingFlow(analysis, draft, model, evidence);
    }

    /// <summary>For tests and for a flow built from a draft already in hand.</summary>
    public static TeachingFlow From(LearningAnalysis analysis, LearningDraft draft, string model, DemonstrationEvidence? evidence = null) =>
        new(analysis, draft, model, evidence);

    public LearningAnalysis Analysis { get; }

    public LearningDraft Draft { get; }

    public string Model { get; }

    /// <summary>What the screenshots showed; null when learning had none.</summary>
    public DemonstrationEvidence? Evidence { get; }

    /// <summary>The decisions as they stand: the row rule chosen decides which ways of working
    /// out each number are offered.</summary>
    public CandidateSet Candidates => _candidates;

    public PlanNames Names => _names;

    public AssembledPlan? Plan { get; private set; }

    public ReplayResult? Replay { get; private set; }

    public TeachingTest? Test { get; private set; }

    public WorkflowVersion? Saved { get; private set; }

    public IReadOnlyList<string> Blockers => Analysis.Candidates.Blockers;

    /// <summary>What the user should know but that doesn't stop anything: the files' findings,
    /// Litos's notes, the model's warnings and any choice that had to be adjusted.</summary>
    public IReadOnlyList<string> Notes =>
    [
        .. Analysis.Findings.Select(f => f.Message),
        .. Analysis.Candidates.Notes,
        .. Draft.Warnings,
        .. Evidence?.Warnings ?? [],
        .. Plan?.Warnings ?? [],
    ];

    public IReadOnlyDictionary<TeachingName, string> NameErrors => _nameErrors;

    /// <summary>The text last typed for a name, valid or not (what the textbox shows).</summary>
    public string NameText(TeachingName field) => _nameText[field];

    /// <summary>The option chosen for a decision right now.</summary>
    public string ChosenId(CandidateSlot slot) =>
        _selection.TryGetValue(slot.SlotId, out var id) && slot.Options.Any(o => o.Id == id) ? id : slot.PreferredId;

    /// <summary>One question per decision the examples leave open. The model's own choice
    /// preselects an option, but only the user can answer.</summary>
    public IReadOnlyList<TeachingQuestion> Questions =>
        _candidates.Slots.Where(s => s.Ambiguous).Select(slot =>
        {
            var drafted = Draft.Questions.FirstOrDefault(q => q.SlotId == slot.SlotId);
            return new TeachingQuestion(
                slot.SlotId,
                drafted?.Text ?? DefaultQuestion(slot),
                slot.Options,
                _answered.Contains(slot.SlotId) ? ChosenId(slot) : null,
                ChosenId(slot),
                // A "seen" line is about the options the model saw; after another row rule rebuilt
                // this decision's options it would describe something else, so it is dropped.
                ReferenceEquals(_candidates, _original) || slot.Kind == SlotKind.Filter ? drafted?.Seen : null);
        }).ToList();

    public bool HasUnansweredQuestions => Questions.Any(q => !q.Answered);

    public TeachingState State
    {
        get
        {
            if (Saved is not null)
                return TeachingState.Approved;
            if (!Analysis.CanLearn)
                return TeachingState.Unsupported;
            if (HasUnansweredQuestions)
                return TeachingState.NeedsClarification;
            if (Plan is not { Ok: true } || Replay is not { Matches: true } || _nameErrors.Count > 0)
                return TeachingState.ReplayFailed;
            if (Test is not null)
                return Test.Passed ? TeachingState.TestPassed : TeachingState.TestFailed;
            return TeachingState.ReplayPassed;
        }
    }

    /// <summary>Questions answered, names valid, and the rules reproduce the example.</summary>
    public bool CanTest => State is TeachingState.ReplayPassed or TeachingState.TestPassed or TeachingState.TestFailed;

    /// <summary>"I opened the report and it's right." Only meaningful after a passing test; any
    /// change clears it.</summary>
    public bool OutputChecked
    {
        get => _outputChecked;
        set => _outputChecked = value && State == TeachingState.TestPassed;
    }

    public bool CanSave => State == TeachingState.TestPassed && OutputChecked;

    /// <summary>Picks an option for a decision (a question's answer or a rules dropdown). Picking a
    /// different row rule rebuilds the options for each number, keeping only what still fits.</summary>
    public void Choose(string slotId, string candidateId)
    {
        ThrowIfSaved();
        var slot = _candidates.Slot(slotId) ?? throw new ArgumentException($"There is no decision \"{slotId}\".", nameof(slotId));
        if (slot.Options.All(o => o.Id != candidateId))
            throw new ArgumentException($"\"{candidateId}\" isn't an option for \"{slot.Title}\".", nameof(candidateId));

        _selection[slotId] = candidateId;
        _answered.Add(slotId);
        if (slot.Kind == SlotKind.Filter)
        {
            _candidates = _original.WithFilter(candidateId);
            // The options for each number were rebuilt for these rows; an earlier pick among the old
            // options means nothing now, so those decisions are open again where they're ambiguous.
            foreach (var aggregate in _candidates.Slots.Where(s => s.Kind == SlotKind.Aggregate))
            {
                _selection.Remove(aggregate.SlotId);
                _answered.Remove(aggregate.SlotId);
            }
        }
        Reassemble();
    }

    /// <summary>Changes a name. Returns why it can't be used, or null. An unusable name is kept as
    /// typed (so the box doesn't fight the user) but blocks testing until it's fixed.</summary>
    public string? Rename(TeachingName field, string text)
    {
        ThrowIfSaved();
        var value = text.Trim();
        _nameText[field] = text;
        var candidate = field switch
        {
            TeachingName.SkillName => _names with { SkillId = value },
            TeachingName.OutputSheet => _names with { OutputSheet = value },
            _ => _names with { FileNamePattern = value },
        };

        var error = field == TeachingName.SkillName && !WorkflowStore.IsValidName(value)
            ? "Use lower-case letters, digits and hyphens, starting with a letter, such as monthly-sales-report."
            : NameIssue(field, candidate);
        if (error is not null)
        {
            _nameErrors[field] = error;
            DiscardTest();
            return error;
        }

        _nameErrors.Remove(field);
        _names = candidate;
        Reassemble();
        return null;
    }

    /// <summary>Where a test writes: a new folder under the workspace's teach-tests, so a test never
    /// lands among real reports.</summary>
    public static string TestOutputDir(string workspace, DateTimeOffset now) =>
        Path.Combine(workspace, "teach-tests", now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));

    /// <summary>The file the skill was taught from would pass trivially, so it isn't a test.</summary>
    public string? RefuseTestInput(LoadedInput fresh) =>
        fresh.Sha256 == Analysis.Source.Sha256 || fresh.Sha256 == Analysis.Example.Sha256
            ? $"{fresh.FileName} is the file you taught from. Pick one the skill hasn't seen, such as next month's file."
            : null;

    /// <summary>Runs the plan as it stands on a fresh file, exactly the way a routine will.</summary>
    public async Task<TeachingTest> TestAsync(LoadedInput fresh, string outputDir, DateTimeOffset now, CancellationToken ct)
    {
        ThrowIfSaved();
        if (!CanTest)
            throw new InvalidOperationException("Answer the questions and make sure the rules reproduce the example before testing.");
        if (RefuseTestInput(fresh) is { } refusal)
            throw new OfficeFileException("taught_file", refusal);

        var plan = Plan!;
        var inputs = new RunInputs(plan.Plan, plan.Validation, Analysis.Template, Analysis.Layout, fresh.Bytes, fresh.FileName, outputDir, now);
        var result = await Task.Run(() => OfficeWorkflowRunner.Run(inputs, ct), ct);
        DiscardTest();
        Test = new TeachingTest(result, fresh.FileName, fresh.Sha256, now);
        return Test;
    }

    /// <summary>Saves the approved skill as the next version. Only after a passing test the user
    /// checked; the test's facts go into the manifest as its approval.</summary>
    public WorkflowVersion Save(LearnedSkillStore store, string buzzyId, DateTimeOffset now)
    {
        if (!CanSave)
            throw new InvalidOperationException("Test the skill on a fresh file and confirm you checked the output before saving.");

        var plan = Plan!;
        var test = Test!;
        var draft = new LearnedSkillDraft(
            _names.SkillId,
            Draft.Description,
            Draft.Objective,
            Draft.Assumptions,
            plan.Plan,
            plan.Validation,
            Analysis.Template,
            Analysis.Layout,
            Facts(Analysis.Source, Analysis.SourceSheet.Style.SheetName, Analysis.SourceSheet.Table),
            Facts(Analysis.Example, Analysis.ExampleSheet.Style.SheetName, Analysis.ExampleSheet.Table),
            Model,
            Analysis.Prompt.SharedPayload,
            test.TestedAt,
            test.InputSha256,
            test.Result.Summary,
            Evidence);
        Saved = store.Save(buzzyId, draft, now);
        return Saved;
    }

    private void Reassemble()
    {
        DiscardTest();
        if (!Analysis.CanLearn)
        {
            Plan = null;
            Replay = null;
            return;
        }
        (Plan, Replay) = SkillLearner.Assemble(Analysis with { Candidates = _candidates }, _selection, _names);
    }

    private void DiscardTest()
    {
        Test = null;
        _outputChecked = false;
    }

    /// <summary>The first plan problem a name causes, worded for the user.</summary>
    private string? NameIssue(TeachingName field, PlanNames names)
    {
        if (!Analysis.CanLearn)
            return null;
        bool Mine(PlanIssue issue) => field == TeachingName.OutputSheet
            ? issue.Path.StartsWith("steps[", StringComparison.Ordinal) && issue.Path.EndsWith(".sheet", StringComparison.Ordinal)
            : issue.Path == "output.fileNamePattern";
        return PlanAssembler.Build(_candidates, _selection, names, Analysis.Shape).Issues.FirstOrDefault(Mine)?.Message;
    }

    private void ThrowIfSaved()
    {
        if (Saved is not null)
            throw new InvalidOperationException("This skill is already saved; teach it again to change it.");
    }

    private static LearnedFileFacts Facts(LoadedInput input, string sheet, Litos.Office.Data.Table table) =>
        new(input.FileName, input.Sha256, sheet, table.ColumnNames.ToList(), table.Rows.Count);

    private static string? FilterSlotId(CandidateSet set) => set.Slots.FirstOrDefault(s => s.Kind == SlotKind.Filter)?.SlotId;

    private static string DefaultQuestion(CandidateSlot slot) => slot.Kind switch
    {
        SlotKind.Filter => "The example fits more than one rule for which rows to keep. Which one did you use?",
        SlotKind.Aggregate => $"More than one calculation gives the example's \"{slot.Key}\". Which one is right?",
        SlotKind.Field => $"What is {slot.Title} in your report?",
        _ => $"Which option is right for \"{slot.Title}\"?",
    };
}
