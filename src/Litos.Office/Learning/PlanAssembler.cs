using Litos.Office.Exec;
using Litos.Office.Plan;
using Litos.Office.Word;
using Litos.Office.Reports;

namespace Litos.Office.Learning;

/// <summary>Names the user (or the model, through Litos's checks) can set; everything else in a
/// plan comes from the chosen candidates.</summary>
public sealed record PlanNames(
    string SkillId,
    string? InputSheet,
    string OutputSheet,
    string FileNamePattern,
    string? GrandTotalLabel = null);

public sealed record AssembledPlan(WorkflowPlan Plan, ValidationSpec Validation, IReadOnlyList<PlanIssue> Issues, IReadOnlyList<string> Warnings)
{
    public bool Ok => Issues.Count == 0;
}

/// <summary>
/// Builds the plan from candidate ids (design §2 PlanAssembler). This is the reason a model can't
/// smuggle a step into a skill: it never writes steps, it only names candidates Litos computed, and
/// an id that doesn't exist falls back to Litos's own preference. The result is validated here
/// and replayed against the example by <see cref="ReplayVerifier"/> before it can be saved.
/// </summary>
public static class PlanAssembler
{
    /// <param name="report">For a filled report (a Word report or a deck), its format and
    /// its data table's column formats; null for an Excel report.</param>
    public static AssembledPlan Build(CandidateSet set, IReadOnlyDictionary<string, string>? selection, PlanNames names,
        ReportShape? report = null)
    {
        var warnings = new List<string>();
        Candidate Chosen(CandidateSlot slot)
        {
            if (selection is not null && selection.TryGetValue(slot.SlotId, out var id))
            {
                var option = slot.Options.FirstOrDefault(o => o.Id == id);
                if (option is not null)
                    return option;
                warnings.Add($"\"{id}\" isn't an option for \"{slot.Title}\"; Litos's own choice was used.");
            }
            return slot.Preferred;
        }

        var filterSlot = set.Slots.First(s => s.Kind == SlotKind.Filter);
        var filter = (FilterChoice)Chosen(filterSlot).Choice;
        var steps = new List<StepSpec>();
        var required = new List<string>();

        foreach (var step in filter.Steps)
        {
            var known = step.ValueType == FilterValueType.Text && set.KnownValues.TryGetValue(step.Column, out var values) ? values : null;
            steps.Add(step with { KnownValues = known });
            required.Add(step.Column);
        }

        var columns = new List<ColumnMap>();
        if (set.Mode == LearningMode.Aggregate)
        {
            var aggregates = new List<AggregateSpec>();
            foreach (var slot in set.Slots.Where(s => s.Kind == SlotKind.Aggregate))
            {
                var aggregate = ((AggregateChoice)Chosen(slot).Choice).Aggregate;
                // A way of working out a number belongs to a choice of rows: if the user picked other
                // rows, use what fits those (CandidateSet.WithFilter rebuilds the options shown).
                if (filter.Measures.TryGetValue(slot.Key, out var fits) && fits.Count > 0
                    && !fits.Any(f => f.Function == aggregate.Function && f.Column == aggregate.Column))
                {
                    warnings.Add($"\"{Describe(aggregate)}\" doesn't reproduce \"{slot.Key}\" with the rows chosen, so \"{Describe(fits[0])}\" was used.");
                    aggregate = fits[0];
                }
                aggregates.Add(aggregate);
                if (aggregate.Column is not null)
                    required.Add(aggregate.Column);
            }
            steps.Add(new GroupAggregateStep(set.Links.Select(l => l.SourceColumn).ToList(), aggregates));
            required.AddRange(set.Links.Select(l => l.SourceColumn));

            foreach (var name in set.ExampleColumns)
            {
                var link = set.Links.FirstOrDefault(l => l.ExampleColumn == name);
                columns.Add(link is not null ? new ColumnMap(link.SourceColumn, name) : new ColumnMap(name, name));
            }
        }
        else
        {
            required.AddRange(set.Links.Select(l => l.SourceColumn));
            columns.AddRange(set.Links.Select(l => new ColumnMap(l.SourceColumn, l.ExampleColumn)));
        }

        if (set.Slots.FirstOrDefault(s => s.Kind == SlotKind.Sort) is { } sortSlot && ((SortChoice)Chosen(sortSlot).Choice).Sort is { } sort)
            steps.Add(sort);

        var label = set.ExampleHasTotal ? names.GrandTotalLabel ?? set.TotalLabel ?? "Grand Total" : null;
        if (report is null or { Format: ReportFormat.Excel })
            steps.Add(new WriteWorkbookStep(PlanValidator.TemplateFileName, names.OutputSheet, columns, set.ExampleHasTotal, label));
        else
        {
            // Each column is written the way the example wrote it; each field as the chosen option.
            var document = report.Columns;
            var formatted = columns.Select((c, i) => i < document.Count ? c with { Number = document[i].Number, Date = document[i].Date } : c).ToList();
            var fields = set.Slots.Where(s => s.Kind == SlotKind.Field)
                .Select(slot => (Slot: slot, Choice: (FieldChoice)Chosen(slot).Choice))
                .Select(f => new DocumentField(f.Slot.Key, f.Choice.Source, f.Choice.Number, f.Choice.Date))
                .ToList();
            steps.Add(report.Format switch
            {
                ReportFormat.Word => new WriteDocumentStep(PlanValidator.DocumentTemplateFileName, formatted, set.ExampleHasTotal, fields, label),
                _ => new WritePresentationStep(PlanValidator.PresentationTemplateFileName, formatted, set.ExampleHasTotal, fields, label),
            });
        }

        var plan = new WorkflowPlan(
            WorkflowPlan.CurrentSchemaVersion,
            names.SkillId,
            1,
            [new PlanInput("input", "xlsx", names.InputSheet, required.Distinct(StringComparer.Ordinal).ToList())],
            steps,
            new PlanOutput(PlanValidator.FormatOf(steps[^1]), names.FileNamePattern, false),
            PlanPolicies.Strict);

        return new AssembledPlan(plan, ValidationRunner.DefaultFor(plan), PlanValidator.Validate(plan), warnings);
    }

    public static string Describe(AggregateSpec a) => a.Function switch
    {
        AggregateFunction.Sum => $"Total of {a.Column}",
        AggregateFunction.Avg => $"Average of {a.Column}",
        AggregateFunction.Max => $"Largest {a.Column}",
        AggregateFunction.Min => $"Smallest {a.Column}",
        _ => "Number of rows",
    };
}
