using System.Globalization;
using Litos.Office.Data;

namespace Litos.Office.Plan;

/// <summary>A problem with a plan: where it is ("steps[2].column") and what is wrong.</summary>
public sealed record PlanIssue(string Path, string Message)
{
    public override string ToString() => $"{Path}: {Message}";
}

/// <summary>The real sheet a plan is about to run on (test or scheduled run).</summary>
public sealed record SchemaContext(string? SheetName, IReadOnlyDictionary<string, ColumnType> Columns)
{
    public static SchemaContext Of(Table table, string? sheetName) =>
        new(sheetName, table.Columns.ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal));
}

/// <summary>
/// Everything a plan must satisfy before it is saved or run (design §4 "Validator rules"). Run after
/// assembly, again on every load for a scheduled run (so a hand-edited workflow.json can't slip
/// through), and with a <see cref="SchemaContext"/> against the real input file. Column references
/// are checked against a running schema: what exists at that step, after earlier steps changed it.
/// </summary>
public static class PlanValidator
{
    public const int MaxSteps = 12;
    public const int MaxRequiredColumns = 100;
    public const int MaxFilterValues = 200;
    public const int MaxValueChars = 200;
    public const int MaxNameChars = 64;
    public const string TemplateFileName = "report-template.xlsx";
    public const string DocumentTemplateFileName = "report-template.docx";
    public const string PresentationTemplateFileName = "report-template.pptx";
    public const int MaxFields = 40;
    private static readonly string[] AllowedTokens = ["{date}", "{period}", "{input}"];

    public static IReadOnlyList<PlanIssue> Validate(WorkflowPlan plan, SchemaContext? context = null)
    {
        var issues = new List<PlanIssue>();
        void Issue(string path, string message) => issues.Add(new PlanIssue(path, message));

        if (plan.SchemaVersion != WorkflowPlan.CurrentSchemaVersion)
            Issue("schemaVersion", $"Only schema version {WorkflowPlan.CurrentSchemaVersion} is supported.");
        if (!SkillNames.IsValid(plan.SkillId))
            Issue("skillId", "Use lower-case letters, digits and hyphens, starting with a letter.");
        if (plan.Version < 1)
            Issue("version", "The version must be 1 or more.");

        // ---- input ----
        var schema = new Dictionary<string, ColumnType?>(StringComparer.Ordinal);
        if (plan.Inputs is not { Count: 1 })
        {
            Issue("inputs", "A plan has exactly one input workbook in this version.");
        }
        else
        {
            var input = plan.Inputs[0];
            if (input.Format != "xlsx")
                Issue("inputs[0].format", "Only xlsx inputs are supported.");
            if (input.Sheet is not null && !IsValidSheetName(input.Sheet))
                Issue("inputs[0].sheet", "That isn't a valid Excel sheet name.");
            if (input.RequiredColumns is not { Count: > 0 })
                Issue("inputs[0].requiredColumns", "List the columns the input must have.");
            else if (input.RequiredColumns.Count > MaxRequiredColumns)
                Issue("inputs[0].requiredColumns", $"At most {MaxRequiredColumns} columns.");
            else
            {
                if (input.RequiredColumns.Distinct(StringComparer.Ordinal).Count() != input.RequiredColumns.Count)
                    Issue("inputs[0].requiredColumns", "A column is listed twice.");
                foreach (var column in input.RequiredColumns)
                {
                    if (string.IsNullOrWhiteSpace(column))
                    {
                        Issue("inputs[0].requiredColumns", "A required column name is blank.");
                        continue;
                    }
                    ColumnType? type = null;
                    if (context is not null)
                    {
                        if (context.Columns.TryGetValue(column, out var real))
                            type = real;
                        else
                            // The same wording used when the file is read (PlanExecutor, ValidationRunner): a
                // missing column means the layout changed, which is what the user needs to hear.
                Issue("inputs[0].requiredColumns", $"Column \"{column}\" is missing. The file layout changed since this skill was learned.");
                    }
                    schema[column] = type;
                }
            }

            if (context is not null && input.Sheet is not null && context.SheetName is not null
                && !string.Equals(input.Sheet, context.SheetName, StringComparison.Ordinal))
                Issue("inputs[0].sheet", $"The input sheet is \"{context.SheetName}\", not \"{input.Sheet}\".");
        }

        // What the input has, before any step changes it: where a field's min/max column must be.
        var inputSchema = new Dictionary<string, ColumnType?>(schema, StringComparer.Ordinal);

        // ---- steps ----
        if (plan.Steps is not { Count: > 0 })
        {
            Issue("steps", "A plan needs at least one step.");
        }
        else
        {
            if (plan.Steps.Count > MaxSteps)
                Issue("steps", $"At most {MaxSteps} steps.");
            var groupSeen = false;
            for (var i = 0; i < plan.Steps.Count; i++)
            {
                var path = $"steps[{i}]";
                var step = plan.Steps[i];
                var isLast = i == plan.Steps.Count - 1;
                if (step is WriteStep != isLast)
                    Issue(path, isLast ? "The last step must write the report." : "Only the last step may write the report.");

                switch (step)
                {
                    case FilterStep filter:
                        CheckFilter(filter, path, schema, Issue);
                        break;
                    case DerivedColumnStep derived:
                        CheckDerived(derived, path, schema, Issue);
                        break;
                    case GroupAggregateStep group:
                        if (groupSeen)
                            Issue(path, "Only one grouping step is allowed.");
                        groupSeen = true;
                        CheckGroup(group, path, schema, Issue);
                        break;
                    case SortStep sort:
                        CheckSort(sort, path, schema, Issue);
                        break;
                    case WriteWorkbookStep write:
                        CheckWrite(write, path, schema, Issue);
                        break;
                    case WriteDocumentStep document:
                        CheckFilled(document, DocumentTemplateFileName, path, schema, inputSchema, Issue);
                        break;
                    case WritePresentationStep presentation:
                        CheckFilled(presentation, PresentationTemplateFileName, path, schema, inputSchema, Issue);
                        break;
                    default:
                        Issue(path, "Unknown step.");
                        break;
                }
            }
        }

        // ---- output and policies ----
        if (plan.Output is null)
            Issue("output", "The output is missing.");
        else
        {
            // The output format follows from how the report is written, never the other way round.
            var format = FormatOf(plan);
            if (plan.Output.Format != format)
                Issue("output.format", $"This report is written as {format}, so the output format must be \"{format}\".");
            if (plan.Output.Overwrite)
                Issue("output.overwrite", "Overwriting existing files is not allowed.");
            CheckFileNamePattern(plan.Output.FileNamePattern, format, Issue);
        }

        if (plan.Policies is null)
            Issue("policies", "The policies are missing.");
        else
        {
            if (plan.Policies.UnknownValue != PolicyAction.Fail)
                Issue("policies.unknownValue", "An unknown value must stop the run in this version.");
            if (plan.Policies.InvalidNumber != PolicyAction.Fail)
                Issue("policies.invalidNumber", "A value that isn't a number must stop the run in this version.");
        }

        return issues;
    }

    private static void CheckFilter(FilterStep filter, string path, Dictionary<string, ColumnType?> schema, Action<string, string> issue)
    {
        if (!Exists(filter.Column, schema, $"{path}.column", issue))
            return;
        var type = schema[filter.Column];
        var isList = filter.Operator is FilterOperator.In or FilterOperator.NotIn;
        var isComparison = filter.Operator is FilterOperator.Gt or FilterOperator.Gte or FilterOperator.Lt or FilterOperator.Lte;

        if (isComparison && filter.ValueType == FilterValueType.Text)
            issue($"{path}.operator", "Greater/less-than comparisons need a number or date value.");
        if (filter.ValueType == FilterValueType.Number && type is not null and not ColumnType.Number)
            issue($"{path}.valueType", $"\"{filter.Column}\" isn't a number column.");
        if (filter.ValueType == FilterValueType.Date && type is not null and not ColumnType.Date)
            issue($"{path}.valueType", $"\"{filter.Column}\" isn't a date column.");

        var literals = isList ? filter.Values : filter.Value is null ? null : [filter.Value];
        if (isList && filter.Value is not null || !isList && filter.Values is not null)
            issue(path, isList ? "Use \"values\" (a list) with in/notIn." : "Use \"value\" (one value) with this operator.");
        if (literals is not { Count: > 0 })
            issue(path, "The filter has no value.");
        else
        {
            if (literals.Count > MaxFilterValues)
                issue($"{path}.values", $"At most {MaxFilterValues} values.");
            foreach (var literal in literals)
            {
                if (literal is null || literal.Length > MaxValueChars)
                    issue(path, $"Each value must be at most {MaxValueChars} characters.");
                else if (filter.ValueType == FilterValueType.Number && !TryNumber(literal, out _))
                    issue(path, $"\"{literal}\" isn't a number.");
                else if (filter.ValueType == FilterValueType.Date && !TryDate(literal, out _))
                    issue(path, $"\"{literal}\" isn't a date in yyyy-MM-dd form.");
            }
        }

        if (filter.KnownValues is not null)
        {
            if (filter.Operator is not (FilterOperator.Equals or FilterOperator.NotEquals or FilterOperator.In or FilterOperator.NotIn))
                issue($"{path}.knownValues", "Known values apply only to equals/notEquals/in/notIn filters.");
            if (filter.KnownValues.Count > MaxFilterValues || filter.KnownValues.Any(v => v is null || v.Length > MaxValueChars))
                issue($"{path}.knownValues", $"At most {MaxFilterValues} known values, each at most {MaxValueChars} characters.");
        }
    }

    private static void CheckDerived(DerivedColumnStep derived, string path, Dictionary<string, ColumnType?> schema, Action<string, string> issue)
    {
        if (!CheckNewName(derived.Name, $"{path}.name", schema, issue))
            return;
        var args = derived.Expr?.Args ?? [];
        var expected = derived.Expr?.Fn switch
        {
            DerivedFunction.Add or DerivedFunction.Sub or DerivedFunction.Mul or DerivedFunction.Div or DerivedFunction.Round => 2,
            DerivedFunction.Year or DerivedFunction.Month => 1,
            _ => -1,
        };
        if (expected < 0)
            issue($"{path}.expr", "Unknown function.");
        else if (args.Count != expected)
            issue($"{path}.expr.args", $"This function takes {expected} argument(s).");

        for (var a = 0; a < args.Count; a++)
        {
            var arg = args[a];
            var argPath = $"{path}.expr.args[{a}]";
            if ((arg.Column is null) == (arg.Number is null))
            {
                issue(argPath, "Give either a column or a number.");
                continue;
            }
            if (arg.Column is not null)
            {
                if (Exists(arg.Column, schema, argPath, issue))
                {
                    var wanted = derived.Expr!.Fn is DerivedFunction.Year or DerivedFunction.Month ? ColumnType.Date : ColumnType.Number;
                    if (schema[arg.Column] is { } t && t != wanted)
                        issue(argPath, $"\"{arg.Column}\" isn't a {wanted.ToString().ToLowerInvariant()} column.");
                }
            }
            else if (!TryNumber(arg.Number!, out var number))
                issue(argPath, $"\"{arg.Number}\" isn't a number.");
            else if (derived.Expr!.Fn == DerivedFunction.Div && a == 1 && number == 0)
                issue(argPath, "Dividing by zero isn't allowed.");
            else if (derived.Expr!.Fn == DerivedFunction.Round && a == 1 && (number < 0 || number > 10 || number != decimal.Truncate(number)))
                issue(argPath, "Round to a whole number of decimals between 0 and 10.");
        }

        if (derived.Expr?.Fn == DerivedFunction.Round && args.Count == 2 && args[1].Column is not null)
            issue($"{path}.expr.args[1]", "Round to a fixed number of decimals, not a column.");

        schema[derived.Name] = ColumnType.Number;
    }

    private static void CheckGroup(GroupAggregateStep group, string path, Dictionary<string, ColumnType?> schema, Action<string, string> issue)
    {
        var keys = group.GroupBy ?? [];
        if (keys.Count == 0)
            issue($"{path}.groupBy", "Group by at least one column.");
        foreach (var key in keys)
            Exists(key, schema, $"{path}.groupBy", issue);
        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
            issue($"{path}.groupBy", "A column is listed twice.");

        var after = keys.Where(schema.ContainsKey).ToDictionary(k => k, k => schema[k], StringComparer.Ordinal);
        var aggregates = group.Aggregates ?? [];
        if (aggregates.Count == 0)
            issue($"{path}.aggregates", "Add at least one total, count or average.");
        for (var a = 0; a < aggregates.Count; a++)
        {
            var aggregate = aggregates[a];
            var aPath = $"{path}.aggregates[{a}]";
            if (aggregate.Function == AggregateFunction.Count)
            {
                if (aggregate.Column is not null)
                    Exists(aggregate.Column, schema, $"{aPath}.column", issue);
            }
            else if (aggregate.Column is null)
                issue($"{aPath}.column", "Say which column to total.");
            else if (Exists(aggregate.Column, schema, $"{aPath}.column", issue) && schema[aggregate.Column] is { } t && t != ColumnType.Number)
                issue($"{aPath}.column", $"\"{aggregate.Column}\" isn't a number column.");

            if (IsValidName(aggregate.As, $"{aPath}.as", issue))
            {
                if (after.ContainsKey(aggregate.As))
                    issue($"{aPath}.as", $"\"{aggregate.As}\" is already a column name.");
                after[aggregate.As] = ColumnType.Number;
            }
        }

        schema.Clear();
        foreach (var (name, type) in after)
            schema[name] = type;
    }

    private static void CheckSort(SortStep sort, string path, Dictionary<string, ColumnType?> schema, Action<string, string> issue)
    {
        if (sort.Keys is not { Count: > 0 })
        {
            issue($"{path}.keys", "Sort by at least one column.");
            return;
        }
        foreach (var key in sort.Keys)
            Exists(key.Column, schema, $"{path}.keys", issue);
    }

    private static void CheckWrite(WriteWorkbookStep write, string path, Dictionary<string, ColumnType?> schema, Action<string, string> issue)
    {
        if (write.Template != TemplateFileName)
            issue($"{path}.template", $"The template must be the skill's own \"{TemplateFileName}\".");
        if (!IsValidSheetName(write.Sheet))
            issue($"{path}.sheet", "That isn't a valid Excel sheet name.");
        if (write.Columns?.Any(c => c.Number is not null || c.Date is not null) == true)
            issue($"{path}.columns", "A workbook report keeps the template's cell formats; columns don't take a number or date format.");
        CheckColumns(write, path, schema, issue);
    }

    /// <summary>The Word report: the same column rules as a workbook, a format for each column
    /// that fits its values, and fields that each name a value Litos can compute.</summary>
    private static void CheckFilled(WriteFilledStep write, string template, string path, Dictionary<string, ColumnType?> schema,
        Dictionary<string, ColumnType?> inputSchema, Action<string, string> issue)
    {
        if (write.Template != template)
            issue($"{path}.template", $"The template must be the skill's own \"{template}\".");
        CheckColumns(write, path, schema, issue);
        for (var c = 0; c < (write.Columns?.Count ?? 0); c++)
        {
            var map = write.Columns![c];
            var type = map.From is not null && schema.TryGetValue(map.From, out var t) ? t : null;
            CheckFormat(map.Number, map.Date, type, $"{path}.columns[{c}]", required: false, issue);
        }

        if (write.Fields is null)
        {
            issue($"{path}.fields", "List the report's fields (the list may be empty).");
            return;
        }
        if (write.Fields.Count > MaxFields)
            issue($"{path}.fields", $"At most {MaxFields} fields.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var f = 0; f < write.Fields.Count; f++)
        {
            var field = write.Fields[f];
            var fPath = $"{path}.fields[{f}]";
            if (field.Id is null || !IsFieldId(field.Id))
                issue($"{fPath}.id", "A field id is \"f\" and a number, such as \"f1\".");
            else if (!ids.Add(field.Id))
                issue($"{fPath}.id", $"Two fields are \"{field.Id}\".");

            if (field.Source is null)
            {
                issue($"{fPath}.source", "Say where the field's value comes from.");
                continue;
            }
            if (field.Source.Kind == ScalarKind.Fixed)
                CheckFixed(field, fPath, issue);
            else if (field.Source.Text is not null)
                issue($"{fPath}.source.text", "Only a fixed value has text.");
            else if (FieldType(field.Source, write, schema, inputSchema, $"{fPath}.source", issue) is { } type)
                CheckFormat(field.Number, field.Date, type, fPath, required: true, issue);
        }
    }

    /// <summary>A fixed value is plain text from the example: bounded, on one line, with no
    /// placeholder braces and no format.</summary>
    private static void CheckFixed(DocumentField field, string path, Action<string, string> issue)
    {
        var text = field.Source.Text;
        if (field.Source.Column is not null)
            issue($"{path}.source.column", "A fixed value doesn't take a column.");
        if (field.Number is not null || field.Date is not null)
            issue(path, "A fixed value is written as it is, without a format.");
        if (text is null || text.Length is 0 or > MaxValueChars || text.Any(char.IsControl)
            || text.Contains("{{", StringComparison.Ordinal) || text.Contains("}}", StringComparison.Ordinal))
            issue($"{path}.source.text", $"A fixed value is 1–{MaxValueChars} characters on one line, without {{{{ or }}}}.");
    }

    /// <summary>What a field's value is (a number or a date), or null after reporting why it can't
    /// be computed. A grand total is of a report column; a min or max is of an input column.</summary>
    private static ColumnType? FieldType(ScalarSource source, WriteFilledStep write, Dictionary<string, ColumnType?> schema,
        Dictionary<string, ColumnType?> inputSchema, string path, Action<string, string> issue)
    {
        var takesColumn = source.Kind is ScalarKind.GrandTotal or ScalarKind.ColumnMin or ScalarKind.ColumnMax;
        if (!takesColumn && source.Column is not null)
        {
            issue($"{path}.column", "This kind of value doesn't take a column.");
            return null;
        }

        switch (source.Kind)
        {
            case ScalarKind.GrandTotal:
                var map = write.Columns?.FirstOrDefault(m => m.As == source.Column);
                if (map is null)
                {
                    issue($"{path}.column", $"\"{source.Column}\" isn't a column of the report.");
                    return null;
                }
                if (map.From is not null && schema.TryGetValue(map.From, out var total) && total is not null and not ColumnType.Number)
                {
                    issue($"{path}.column", $"\"{source.Column}\" isn't a number column, so it has no total.");
                    return null;
                }
                return ColumnType.Number;
            case ScalarKind.ColumnMin or ScalarKind.ColumnMax:
                if (source.Column is null || !inputSchema.TryGetValue(source.Column, out var type))
                {
                    issue($"{path}.column", $"\"{source.Column}\" isn't a column of the input.");
                    return null;
                }
                if (type is not null and not (ColumnType.Number or ColumnType.Date))
                {
                    issue($"{path}.column", $"\"{source.Column}\" isn't a number or date column.");
                    return null;
                }
                // Unknown until the real file is seen: whichever format the field has decides.
                return type ?? ColumnType.Empty;
            case ScalarKind.RunDate or ScalarKind.RunMonth or ScalarKind.PreviousMonth:
                return ColumnType.Date;
            case ScalarKind.OutputRowCount or ScalarKind.IncludedRows or ScalarKind.ExcludedRows or ScalarKind.SourceRows:
                return ColumnType.Number;
            default:
                issue($"{path}.kind", "Unknown kind of value.");
                return null;
        }
    }

    /// <summary>A number format for a number, a date format for a date; never both. A column may
    /// have neither (its values are written as they read); a field always has one.</summary>
    private static void CheckFormat(NumberFormat? number, DateFormat? date, ColumnType? type, string path, bool required, Action<string, string> issue)
    {
        if (number is not null && date is not null)
        {
            issue(path, "Give a number format or a date format, not both.");
            return;
        }
        if (required && number is null && date is null)
            issue(path, "Say how the value is written (a number or a date format).");
        if (number is not null)
        {
            if (type is ColumnType.Date)
                issue($"{path}.number", "This is a date, so it needs a date format.");
            if (number.Decimals is < 0 or > NumberFormat.MaxDecimals)
                issue($"{path}.number.decimals", $"Use 0 to {NumberFormat.MaxDecimals} decimals.");
            if (!Enum.IsDefined(number.Grouping))
                issue($"{path}.number.grouping", "Unknown digit grouping.");
            if (!IsAffix(number.Prefix) || !IsAffix(number.Suffix))
                issue($"{path}.number", $"A prefix or suffix is at most {NumberFormat.MaxAffixChars} characters, with no digits or {{ }} < > &.");
        }
        if (date is not null)
        {
            if (type is ColumnType.Number)
                issue($"{path}.date", "This is a number, so it needs a number format.");
            if (date.Pattern is null || !TextValues.IsKnownDatePattern(date.Pattern))
                issue($"{path}.date.pattern", "That isn't one of the date formats Litos writes.");
        }
    }

    private static bool IsAffix(string? affix) =>
        affix is not null && affix.Length <= NumberFormat.MaxAffixChars
        && !affix.Any(c => char.IsControl(c) || char.IsAsciiDigit(c) || c is '{' or '}' or '<' or '>' or '&');

    /// <summary>The output format a plan's last step writes: the one place it is decided.</summary>
    public static string FormatOf(WorkflowPlan plan) => FormatOf(plan.Steps?.LastOrDefault());

    public static string FormatOf(StepSpec? lastStep) => lastStep switch
    {
        WriteDocumentStep => "docx",
        WritePresentationStep => "pptx",
        _ => "xlsx",
    };

    /// <summary>"f1" to "f999": the placeholder name a field has in the template.</summary>
    internal static bool IsFieldId(string id) =>
        id.Length is >= 2 and <= 4 && id[0] == 'f' && id[1] is >= '1' and <= '9' && id[1..].All(char.IsAsciiDigit);

    private static void CheckColumns(WriteStep write, string path, Dictionary<string, ColumnType?> schema, Action<string, string> issue)
    {
        if (write.Columns is not { Count: > 0 })
            issue($"{path}.columns", "Choose at least one column for the report.");
        else
        {
            var headings = new HashSet<string>(StringComparer.Ordinal);
            for (var c = 0; c < write.Columns.Count; c++)
            {
                var map = write.Columns[c];
                Exists(map.From, schema, $"{path}.columns[{c}].from", issue);
                if (IsValidName(map.As, $"{path}.columns[{c}].as", issue) && !headings.Add(map.As))
                    issue($"{path}.columns[{c}].as", $"Two report columns are headed \"{map.As}\".");
            }
        }
        if (write.GrandTotalLabel is { } label && (label.Length > MaxNameChars || label.Any(char.IsControl)))
            issue($"{path}.grandTotalLabel", $"The total label must be at most {MaxNameChars} characters.");
    }

    private static void CheckFileNamePattern(string? pattern, string format, Action<string, string> issue)
    {
        const string path = "output.fileNamePattern";
        if (string.IsNullOrWhiteSpace(pattern))
        {
            issue(path, "Give the report a file name.");
            return;
        }
        if (pattern.Length > 100)
            issue(path, "At most 100 characters.");
        if (!pattern.EndsWith("." + format, StringComparison.OrdinalIgnoreCase))
            issue(path, $"The file name must end in .{format}.");
        if (pattern.IndexOfAny(['/', '\\', ':']) >= 0 || pattern.Contains("..", StringComparison.Ordinal))
            issue(path, "The file name can't contain a folder or '..'.");
        var stripped = AllowedTokens.Aggregate(pattern, (p, t) => p.Replace(t, "", StringComparison.Ordinal));
        if (stripped.IndexOfAny(['{', '}']) >= 0)
            issue(path, "Only {date}, {period} and {input} can be used in the file name.");
    }

    private static bool Exists(string? column, Dictionary<string, ColumnType?> schema, string path, Action<string, string> issue)
    {
        if (column is not null && schema.ContainsKey(column))
            return true;
        issue(path, $"There is no column \"{column}\" at this step.");
        return false;
    }

    private static bool CheckNewName(string? name, string path, Dictionary<string, ColumnType?> schema, Action<string, string> issue)
    {
        if (!IsValidName(name, path, issue))
            return false;
        if (schema.ContainsKey(name!))
        {
            issue(path, $"\"{name}\" is already a column name.");
            return false;
        }
        return true;
    }

    /// <summary>A heading or new column name: 1–64 characters, no control characters, and never
    /// starting like a formula.</summary>
    private static bool IsValidName(string? name, string path, Action<string, string> issue)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameChars || name.Any(char.IsControl))
        {
            issue(path, $"Names must be 1–{MaxNameChars} characters.");
            return false;
        }
        if (name[0] is '=' or '+' or '-' or '@')
        {
            issue(path, "A name can't start with = + - or @.");
            return false;
        }
        return true;
    }

    internal static bool IsValidSheetName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 31 && name.IndexOfAny(['[', ']', ':', '*', '?', '/', '\\']) < 0
        && !name.StartsWith('\'') && !name.EndsWith('\'');

    public static bool TryNumber(string text, out decimal value) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value);

    public static bool TryDate(string text, out DateTime value) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
}
