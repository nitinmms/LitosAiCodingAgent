using System.Text;
using System.Text.Json;
using Litos.Agent.Messages;
using Litos.Agent.Tools;
using Litos.VoiceDrive.Agent.Reading;
using Litos.VoiceDrive.Agent.Tools;
using Litos.VoiceDrive.Core.Link;

namespace Litos.VoiceDrive.Agent.Grill;

/// <summary>What preparing a grilling needs from Litos: the shared files, its model with no tools, web search and memory.</summary>
public sealed class GrillSources
{
    public required GrillStore Store { get; init; }
    public required Func<IReadOnlyList<SharedFile>> Files { get; init; }

    /// <summary>One call to Litos's model with no tools (instructions, content); null when there is no model or it failed.</summary>
    public required Func<string, IReadOnlyList<ContentBlock>, CancellationToken, Task<string?>> Ask { get; init; }

    /// <summary>A web search's text with its sources, or null with no search key, no signal, or an error. Null itself when there is no search at all.</summary>
    public Func<string, CancellationToken, Task<string?>>? Search { get; init; }

    /// <summary>What memory knows that bears on the words (for plans, §4.7).</summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<string>>> Memory { get; init; } = (_, _) => Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>
/// prepare_grilling (docs/voice-drive-grillme.md §4.2, §4.6, §4.7): Litos prepares the question bank for a grilling on
/// a shared deck or document, an opinion, or a plan, with one call to its model with no tools (the material may try to
/// give orders), and saves it ready for the live voice's grill tool. The phone checks the deck's sums itself.
/// </summary>
public sealed class GrillPreparer(GrillSources sources) : PhoneTool("prepare_grilling",
    "Prepare a spoken grilling of the driver: hard questions on a shared presentation or document (kind deck), on an opinion of theirs (kind opinion), "
    + "on a plan they're weighing (kind plan), or a practice job interview (kind interview). The live assistant then asks the questions one at a time. For opinions and plans, pass the view or plan "
    + "exactly as the driver confirmed it.",
    new
    {
        type = "object",
        properties = new
        {
            kind = new { type = "string", @enum = new[] { GrillKind.Deck, GrillKind.Opinion, GrillKind.Plan, GrillKind.Interview } },
            file = new { type = "string", description = "deck: the shared file's name from shared_files, or words from it; leave out for the newest." },
            audience = new { type = "string", description = "deck: who will question them (\"the CFO\", \"a customer\"); interview: who interviews (\"the hiring manager\", \"a panel\"). Leave out if not said." },
            role = new { type = "string", description = "interview: the job, e.g. \"product manager\"." },
            company = new { type = "string", description = "interview: the company, if said." },
            job = new { type = "string", description = "interview: the shared file with the job description (its name or words from it), or the job description itself if the driver said it." },
            cv = new { type = "string", description = "interview: the shared file with the driver's CV (its name or words from it)." },
            from_slide = new { type = "integer", description = "deck: the first slide, if the driver named a part." },
            to_slide = new { type = "integer", description = "deck: the last slide, if the driver named a part." },
            subject = new { type = "string", description = "opinion or plan: a short title, e.g. \"four-day weeks\", \"the bakery plan\"." },
            view = new { type = "string", description = "opinion: the claim and the driver's reasons; plan: what, when and why. In the driver's own words, as they confirmed it." },
            facts = new { type = "string", description = "plan: the money, timeline and people involved, as far as the driver said." },
            facts_only = new { type = "boolean", description = "opinion: the driver asked to argue only the facts." },
            count = new { type = "integer", description = "How many questions (default 12 for a deck, 10 otherwise)." },
        },
        required = new[] { "kind" },
    })
{
    public const int MaxSlides = 60, MaxDeckChars = 120_000, MaxSearchChars = 12_000;

    static readonly Dictionary<string, string[]> KindOrder = new()
    {
        [GrillKind.Deck] = ["numbers", "evidence", "audience", "gap"],
        [GrillKind.Opinion] = ["weak_link", "evidence", "assumption", "counterexample", "other_side", "consequence", "crux"],
        [GrillKind.Plan] = ["premortem", "risk", "dependency", "cost", "plan_b", "people", "first_step"],
        [GrillKind.Interview] = ["opener", "experience", "cv_probe", "technical", "gap", "motivation", "closing"],
    };

    /// <summary>Kinds that share a rank, so the model's own "hardest first" order is kept between them.</summary>
    static int Rank(string kind, string questionKind) => (kind, questionKind) switch
    {
        (GrillKind.Plan, "risk" or "dependency" or "cost") => 1,
        (GrillKind.Plan, "plan_b" or "people") => 2,
        (GrillKind.Plan, "first_step") => 3,
        (GrillKind.Opinion, "assumption" or "counterexample") => 2,
        (GrillKind.Opinion, "other_side" or "consequence") => 3,
        (GrillKind.Opinion, "crux") => 4,
        (GrillKind.Interview, "experience" or "cv_probe" or "technical") => 1,
        (GrillKind.Interview, "gap" or "motivation") => 2,
        (GrillKind.Interview, "closing") => 3,
        _ => Array.IndexOf(KindOrder[kind], questionKind),
    };

    protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
    {
        var kind = args.Str("kind")?.ToLowerInvariant();
        if (!GrillKind.Known(kind)) throw new ToolProblem("'kind' must be deck, opinion or plan.");
        var count = Math.Clamp(args.Int("count") ?? (kind == GrillKind.Deck ? 12 : 10), 3, 20);
        var state = kind switch
        {
            GrillKind.Deck => await DeckAsync(args, count, ct),
            GrillKind.Opinion => await OpinionAsync(args, count, ct),
            GrillKind.Interview => await InterviewAsync(args, count, ct),
            _ => await PlanAsync(args, count, ct),
        };
        foreach (var old in sources.Store.All().Where(s => s.Status == GrillStatus.Ready)) sources.Store.Delete(old.Id); // replaced before it began
        sources.Store.Save(state);
        var ready = new StringBuilder($"The grilling is ready: {state.Questions.Count} questions on {state.Spoken}");
        ready.Append(state.Kind switch
        {
            GrillKind.Opinion => $", arguing the other side{(state.NoEvidence ? " from reasoning alone (no evidence could be looked up)" : $", with {state.Evidence.Count} pieces of evidence found")}",
            GrillKind.Plan => ", starting with a premortem",
            GrillKind.Interview => state.Audience.Length > 0 ? $", as {state.Audience} would ask" : ", as the hiring manager would ask",
            _ => state.Audience.Length > 0 ? $", as {state.Audience} would ask, the hardest first" : ", the hardest first",
        }).Append('.');
        foreach (var note in state.Notes) ready.Append(' ').Append(note);
        ready.Append(" Tell the live assistant to call grill with action start now: it gives the first question and how to ask.");
        return ToolResult.Ok(ready.ToString());
    }

    // ---------- a deck or document (§4.2) ----------

    async Task<GrillState> DeckAsync(Args args, int count, CancellationToken ct)
    {
        var all = sources.Files();
        var file = SharedFilesTool.Find(all, args.Str("file")) ?? throw new ToolProblem(all.Count == 0 ? "The driver hasn't shared anything to be grilled on." : "No shared file matches. Use shared_files list.");
        var text = SharedFilesTool.TextOf(file) ?? throw new ToolProblem($"\"{file.Name}\" has no text kept on the phone.");
        var slides = GrillChecks.Slides(text).ToList();
        var state = new GrillState { Kind = GrillKind.Deck, Subject = file.Name, SharedFileId = file.FileId, Audience = args.Str("audience")?.Trim() ?? "" };

        var numbered = slides.Any(s => s.Number > 0);
        if (numbered)
        {
            int? from = args.Int("from_slide"), to = args.Int("to_slide");
            if (from is not null || to is not null)
            {
                slides = [.. slides.Where(s => s.Number >= (from ?? 1) && s.Number <= (to ?? int.MaxValue))];
                if (slides.Count == 0) throw new ToolProblem($"\"{file.Name}\" has no slides or pages in that range.");
            }
            if (slides.Count > MaxSlides)
            {
                state.Notes.Add($"Only slides {slides[0].Number} to {slides[MaxSlides - 1].Number} are covered: a longer deck is grilled a part at a time; say so.");
                slides = slides[..MaxSlides];
            }
            var pictures = slides.Where(s => s.Text.Contains(DocumentText.PictureOnly, StringComparison.Ordinal)).Select(s => s.Number).ToList();
            if (pictures.Count > 0) state.Notes.Add($"Slides {string.Join(", ", pictures)} are mostly pictures, so any numbers in them weren't checked.");
        }

        var deck = string.Join("\n\n", slides.Select(s => s.Number > 0 ? $"## Slide {s.Number}\n{s.Text}" : s.Text));
        if (deck.Length > MaxDeckChars) deck = deck[..MaxDeckChars];
        var reply = await sources.Ask(GrillPrompts.PrepareDeck(state.Audience, count), [new TextBlock(Untrusted.Wrap(file.Name, deck))], ct)
            ?? throw new ToolProblem("Litos's model couldn't prepare the questions just now (no signal, or the key isn't working).");
        var checks = GrillChecks.Check(slides);
        Fill(state, reply, count, numbered, checks);
        return state;
    }

    // ---------- an opinion (§4.6) ----------

    async Task<GrillState> OpinionAsync(Args args, int count, CancellationToken ct)
    {
        var view = args.Str("view") ?? throw new ToolProblem("'view' is required: the claim and the driver's reasons, as they confirmed it.");
        var state = new GrillState { Kind = GrillKind.Opinion, View = view.Trim(), FactsOnly = args.Bool("facts_only"), Subject = args.Str("subject")?.Trim() ?? "" };
        var found = await SearchBothWaysAsync(
            [$"strongest evidence against: {view}", $"strongest evidence for: {view}"], ct);
        state.NoEvidence = found is null;
        var content = new StringBuilder($"The driver's view, as they confirmed it: {view}\n");
        if (found is not null) content.Append('\n').Append(found);
        var reply = await sources.Ask(GrillPrompts.PrepareOpinion(count, found is not null, state.FactsOnly), [new TextBlock(content.ToString())], ct)
            ?? throw new ToolProblem("Litos's model couldn't prepare the questions just now (no signal, or the key isn't working).");
        Fill(state, reply, count, false, []);
        if (state.NoEvidence) state.Notes.Add("No evidence could be looked up (no search key or no signal), so it argues from reasoning alone.");
        return state;
    }

    // ---------- a plan (§4.7) ----------

    async Task<GrillState> PlanAsync(Args args, int count, CancellationToken ct)
    {
        var plan = args.Str("view") ?? throw new ToolProblem("'view' is required: the plan (what, when and why), as the driver confirmed it.");
        var facts = args.Str("facts")?.Trim();
        var remembered = await sources.Memory(plan + " " + facts, ct);
        var state = new GrillState
        {
            Kind = GrillKind.Plan,
            View = plan.Trim(),
            Subject = args.Str("subject")?.Trim() ?? "",
            Facts = string.Join("\n", new[] { facts, remembered.Count > 0 ? "From memory: " + string.Join("; ", remembered) : null }.Where(f => !string.IsNullOrWhiteSpace(f))),
        };
        var found = await SearchBothWaysAsync([$"typical costs, risks, rules and common reasons for failure: {plan}"], ct);
        state.NoEvidence = found is null;
        var content = new StringBuilder($"The plan, as the driver confirmed it: {plan}\n");
        if (!string.IsNullOrWhiteSpace(facts)) content.Append($"The facts they gave: {facts}\n");
        if (remembered.Count > 0) content.Append("What Litos remembers about them (from their own earlier conversations):\n").AppendJoin("\n", remembered.Select(m => "- " + m)).Append('\n');
        if (found is not null) content.Append('\n').Append(found);
        var reply = await sources.Ask(GrillPrompts.PreparePlan(count, found is not null), [new TextBlock(content.ToString())], ct)
            ?? throw new ToolProblem("Litos's model couldn't prepare the questions just now (no signal, or the key isn't working).");
        Fill(state, reply, count, false, []);
        return state;
    }

    // ---------- a practice interview ----------

    async Task<GrillState> InterviewAsync(Args args, int count, CancellationToken ct)
    {
        var role = args.Str("role")?.Trim() ?? throw new ToolProblem("'role' is required: the job they're interviewing for.");
        var company = args.Str("company")?.Trim();
        var all = sources.Files();
        // The job description: a shared file if one matches, otherwise the words given; the CV: a shared file only.
        var jobArg = args.Str("job");
        var jobFile = jobArg is null ? null : SharedFilesTool.Find(all, jobArg);
        var jobText = jobFile is not null ? SharedFilesTool.TextOf(jobFile) : jobArg is { Length: > 60 } said ? said : null;
        var cvArg = args.Str("cv");
        var cvFile = cvArg is null ? null : SharedFilesTool.Find(all, cvArg) ?? throw new ToolProblem($"No shared file matches the CV \"{cvArg}\". Use shared_files list.");
        var cvText = cvFile is null ? null : SharedFilesTool.TextOf(cvFile);
        var remembered = await sources.Memory($"{role} work experience skills career", ct);
        var state = new GrillState
        {
            Kind = GrillKind.Interview,
            Subject = company is { Length: > 0 } ? $"{role} at {company}" : role,
            Audience = args.Str("audience")?.Trim() ?? "",
            Facts = string.Join("\n", new[]
            {
                jobFile is not null ? $"Job description: {jobFile.Name}" : jobText is not null ? "Job description: as the driver said it" : null,
                cvFile is not null ? $"CV: {cvFile.Name}" : null,
                remembered.Count > 0 ? "From memory: " + string.Join("; ", remembered) : null,
            }.Where(f => f is not null)),
        };
        var found = company is { Length: > 0 } ? await SearchBothWaysAsync([$"{company}: what the company does, recent news, values and its interview process for {role}"], ct) : null;
        state.NoEvidence = found is null;
        var content = new StringBuilder($"The role: {role}{(company is { Length: > 0 } ? $" at {company}" : "")}\n");
        if (jobText is not null) content.Append('\n').Append(Untrusted.Wrap("job description", Cut(jobText))).Append('\n');
        if (cvText is not null) content.Append('\n').Append(Untrusted.Wrap("the driver's CV", Cut(cvText))).Append('\n');
        if (remembered.Count > 0) content.Append("\nWhat Litos remembers about them:\n").AppendJoin("\n", remembered.Select(m => "- " + m)).Append('\n');
        if (found is not null) content.Append('\n').Append(found);
        var reply = await sources.Ask(GrillPrompts.PrepareInterview(state.Subject, state.Audience, count, jobText is not null, cvText is not null, found is not null), [new TextBlock(content.ToString())], ct)
            ?? throw new ToolProblem("Litos's model couldn't prepare the questions just now (no signal, or the key isn't working).");
        Fill(state, reply, count, false, []);
        if (jobText is null) state.Notes.Add("There was no job description, so the questions are what this role usually needs.");
        if (cvText is null) state.Notes.Add("There was no CV, so nothing on it is probed; sharing one makes the questions sharper.");
        return state;
    }

    static string Cut(string text) => text.Length <= 30_000 ? text : text[..30_000];

    /// <summary>The searches' results together (already marked untrusted by the search), or null when none answered.</summary>
    async Task<string?> SearchBothWaysAsync(IReadOnlyList<string> queries, CancellationToken ct)
    {
        if (sources.Search is null) return null;
        var results = await Task.WhenAll(queries.Select(q => sources.Search(q, ct)));
        var found = results.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r!.Length > MaxSearchChars ? r[..MaxSearchChars] : r).ToList();
        return found.Count == 0 ? null : string.Join("\n\n", found);
    }

    // ---------- the bank ----------

    /// <summary>The model's questions, checked, ordered by kind and cut to the count, with the phone's own sum checks first.</summary>
    internal static void Fill(GrillState state, string reply, int count, bool needSlide, IReadOnlyList<GrillQuestion> checks)
    {
        using var doc = Parse(reply) ?? throw new ToolProblem("Litos's model didn't give the questions in a usable form. Try again.");
        var root = doc.RootElement;
        if (state.Subject.Length == 0) state.Subject = Str(root, "subject") is { Length: > 0 } s ? s : Shorten(state.View ?? "this");
        if (!state.NoEvidence && root.TryGetProperty("evidence", out var evidence) && evidence.ValueKind == JsonValueKind.Array)
            foreach (var e in evidence.EnumerateArray())
            {
                var item = new GrillEvidence { Id = Int(e, "id") ?? state.Evidence.Count + 1, Finding = Str(e, "finding"), Source = Str(e, "source"), Year = Str(e, "year") is { Length: > 0 } y ? y : null, Strength = Str(e, "strength"), Side = Str(e, "side").ToLowerInvariant() };
                if (item.Finding.Length > 0 && item.Source.Length > 0) state.Evidence.Add(item);
            }
        var known = KindOrder[state.Kind];
        var questions = new List<GrillQuestion>();
        if (root.TryGetProperty("questions", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var q in list.EnumerateArray())
            {
                var question = new GrillQuestion
                {
                    Slide = Int(q, "slide") is > 0 and var n ? n : null,
                    Kind = Str(q, "kind").ToLowerInvariant(),
                    Question = Str(q, "question"),
                    GoodAnswer = Str(q, "good_answer"),
                    FollowUp = Str(q, "follow_up"),
                    FactOrValue = Str(q, "fact_or_value").ToLowerInvariant() switch { "fact" => "fact", "value" => "value", _ => null },
                    EvidenceIds = q.TryGetProperty("evidence_ids", out var ids) && ids.ValueKind == JsonValueKind.Array ? [.. ids.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Number).Select(i => i.GetInt32())] : [],
                };
                if (question.Question.Length == 0 || !known.Contains(question.Kind)) continue;
                if (needSlide && question.Slide is null) continue;
                questions.Add(question);
            }

        if (state.Kind == GrillKind.Opinion)
        {
            var evidenceIds = state.Evidence.Select(e => e.Id).ToHashSet();
            if (state.Evidence.Count == 0) questions.RemoveAll(q => q.Kind == "evidence");
            foreach (var q in questions) q.EvidenceIds.RemoveAll(id => !evidenceIds.Contains(id));
            questions.RemoveAll(q => q.Kind == "crux");
            if (state.FactsOnly) questions.RemoveAll(q => q.FactOrValue == "value");
            questions.Add(Crux(root, list));
        }
        if (state.Kind == GrillKind.Plan)
        {
            var premortem = questions.FirstOrDefault(q => q.Kind == "premortem") ?? new GrillQuestion
            {
                Kind = "premortem",
                Question = "Imagine it's a year from now and the plan has failed. What's the most likely reason?",
                GoodAnswer = "Names a specific, likely cause, not bad luck, and what would show it early.",
                FollowUp = "And what would you do in the first month to make that less likely?",
            };
            questions.RemoveAll(q => q.Kind == "premortem");
            questions.Insert(0, premortem);
            if (!questions.Any(q => q.Kind == "first_step"))
                questions.Add(new GrillQuestion
                {
                    Kind = "first_step",
                    Question = "What's the smallest, cheapest way to test the riskiest part before you commit?",
                    GoodAnswer = "A concrete test that costs little, with a date and what result would change the plan.",
                    FollowUp = "When could you start it, and what result would make you stop?",
                });
        }

        if (state.Kind == GrillKind.Interview)
        {
            var opener = questions.FirstOrDefault(q => q.Kind == "opener") ?? new GrillQuestion
            {
                Kind = "opener",
                Question = "Let's start with you: tell me about yourself and what brings you to this role.",
                GoodAnswer = "Two minutes at most: where they are now, the experience that fits this role best, and why this role next.",
                FollowUp = "And what's the one thing from your experience you'd want me to remember?",
            };
            var closing = questions.FirstOrDefault(q => q.Kind == "closing") ?? new GrillQuestion
            {
                Kind = "closing",
                Question = "That's all from me. What would you like to ask us?",
                GoodAnswer = "One or two real questions about the role, the team or how success is measured, not pay or holidays first.",
                FollowUp = "Anything about the team you'd be joining?",
            };
            questions.RemoveAll(q => q.Kind is "opener" or "closing");
            questions.Insert(0, opener);
            questions.Add(closing);
        }

        var ordered = checks.Concat(questions).Select((q, i) => (q, i)).OrderBy(x => Rank(state.Kind, x.q.Kind)).ThenBy(x => x.i).Select(x => x.q).ToList();
        var tailKind = state.Kind switch { GrillKind.Opinion => "crux", GrillKind.Plan => "first_step", GrillKind.Interview => "closing", _ => null };
        var tail = ordered.Where(q => q.Kind == tailKind).Take(2).ToList();
        var body = ordered.Where(q => q.Kind != tailKind).Take(Math.Max(1, count - tail.Count)).ToList();
        state.Questions = [.. body, .. tail];
        if (state.Questions.Count == 0) throw new ToolProblem("Litos's model gave no usable questions. Try again.");
        for (var i = 0; i < state.Questions.Count; i++) state.Questions[i].Id = i + 1;
    }

    static GrillQuestion Crux(JsonElement root, JsonElement list)
    {
        if (list.ValueKind == JsonValueKind.Array)
            foreach (var q in list.EnumerateArray())
                if (Str(q, "kind").Equals("crux", StringComparison.OrdinalIgnoreCase) && Str(q, "question").Length > 0)
                    return new GrillQuestion { Kind = "crux", Question = Str(q, "question"), GoodAnswer = Str(q, "good_answer"), FollowUp = Str(q, "follow_up"), FactOrValue = "fact" };
        return new GrillQuestion
        {
            Kind = "crux",
            Question = "What would change your mind about this?",
            GoodAnswer = "Names specific evidence or an event that would make them think again: a view held for good reasons can say what would overturn it.",
            FollowUp = "If nothing could, is that a question of evidence, or of what you value?",
            FactOrValue = "fact",
        };
    }

    static JsonDocument? Parse(string reply)
    {
        var start = reply.IndexOf('{');
        var end = reply.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            return JsonDocument.Parse(reply[start..(end + 1)], new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind is JsonValueKind.Number ? v.GetRawText() : "").Trim()
        : "";

    static int? Int(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        ? v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var p) ? p : null
        : null;

    static string Shorten(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length <= 6 ? text.Trim() : string.Join(' ', words[..6]) + "…";
    }
}
