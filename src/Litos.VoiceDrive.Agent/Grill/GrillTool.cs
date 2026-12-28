using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Agent.Grill;

/// <summary>
/// grill (docs/voice-drive-grillme.md §4.3): the live voice's own tool during a grilling, answered on the phone at once.
/// It keeps the place (which question, what happened to each), restates the role with each question, counts drifts,
/// and survives standby, a new connection and the next drive, because every action is a read and write of the state
/// file. Only <c>end</c> starts something more: the feedback job, which it doesn't wait for.
/// </summary>
/// <param name="position">The drive's journey and the last line said so far, to mark where a grilling's answers are.</param>
/// <param name="feedback">Starts the feedback job for an ended grilling; false when it couldn't start.</param>
public sealed class GrillTool(GrillStore store, Func<(string JourneyId, int LastSeq)> position, Func<GrillState, bool> feedback)
{
    public const string Name = "grill";

    /// <summary>The drifts after which the voice offers a pause, once (§4.3).</summary>
    public const int DriftsBeforeOffer = 3;

    readonly object _gate = new();

    public LocalTool Tool() => new(Name,
        "Run a grilling Litos has prepared (a deck, an opinion, a plan or a practice interview): start it, move to the next question with your verdict on the answer, "
        + "repeat, go easier or harder, pause, resume, end, check status, report a drift, or retry the questions the driver struggled with last time.",
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("start", "next", "repeat", "easier", "harder", "pause", "resume", "end", "status", "drift", "retry") },
                ["verdict"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(GrillVerdict.Strong, GrillVerdict.Partial, GrillVerdict.Weak, GrillVerdict.Skipped), ["description"] = "For next: how good the answer was." },
                ["said"] = new JsonObject { ["type"] = "string", ["description"] = "For next: a few words on what the driver answered." },
                ["drifted"] = new JsonObject { ["type"] = "boolean", ["description"] = "For next: the driver wandered off the question before answering." },
                ["confirm"] = new JsonObject { ["type"] = "boolean", ["description"] = "For start or retry: the driver agreed to set aside the grilling that's paused." },
            },
            ["required"] = new JsonArray("action"),
        },
        GrillPrompts.Guidance,
        Run);

    public string Run(string json)
    {
        JsonElement args;
        try
        {
            args = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json).RootElement;
        }
        catch (JsonException)
        {
            return "The arguments weren't valid JSON.";
        }
        var action = Str(args, "action")?.ToLowerInvariant();
        lock (_gate)
            return action switch
            {
                "start" => Start(store.Ready(), Bool(args, "confirm")),
                "retry" => Retry(Bool(args, "confirm")),
                "next" => Next(Str(args, "verdict"), Str(args, "said"), Bool(args, "drifted")),
                "repeat" => WithLive(s => GrillPrompts.Asking(s, s.Question!) + "\n" + GrillPrompts.Reminder(s)),
                "easier" or "harder" => WithLive(s =>
                {
                    s.Tone = action == "easier" ? GrillTone.Easier(s.Tone) : GrillTone.Harder(s.Tone);
                    store.Save(s);
                    return $"The tone is now {GrillPrompts.ToneWords(s.Tone)}. Say so in a few words and carry on with the current question.";
                }),
                "pause" => WithLive(s =>
                {
                    Close(s, GrillStatus.Paused);
                    return $"Paused at question {s.Current + 1} of {s.Questions.Count}. Say so briefly; it can carry on any time, in this drive or the next (grill resume).";
                }),
                "resume" => Resume(),
                "end" => End(),
                "status" => WithLive(s => $"Question {s.Current + 1} of {s.Questions.Count}; so far: {s.Tally()}. Tone: {s.Tone}."),
                "drift" => WithLive(s => Drift(s) ?? "Noted. Bring them back to the question in one short sentence."),
                _ => "'action' must be start, next, repeat, easier, harder, pause, resume, end, status, drift or retry.",
            };
    }

    /// <summary>A phone call started: the grilling being asked pauses by itself (§7). True when one did.</summary>
    public bool PauseForCall()
    {
        lock (_gate)
        {
            if (store.Live() is not { Status: GrillStatus.Active } live) return false;
            Close(live, GrillStatus.Paused);
            return true;
        }
    }

    string Start(GrillState? ready, bool confirm)
    {
        if (ready is null)
            return "No grilling is ready. Ask Litos to prepare one with ask_litos (for a deck: the file and the audience; for an opinion or a plan: restate it and confirm first).";
        if (store.Live() is { } other && other.Id != ready.Id)
        {
            if (!confirm)
                return $"There's a paused grilling on {other.Spoken} at question {other.Current + 1} of {other.Questions.Count}. Ask the driver whether to start the new one anyway; "
                    + "if they agree, call grill start again with confirm true; otherwise call grill resume.";
            Close(other, GrillStatus.Ended); // set aside, with no feedback: they chose the new one
        }
        Open(ready);
        return $"The grilling on {ready.Spoken} has begun: {ready.Questions.Count} questions.\n{GrillPrompts.RolePlay(ready)}\n\n{Asking(ready)}";
    }

    /// <summary>Another round on the weak and partial answers of the last grilling, with no new preparation (§4.5).</summary>
    string Retry(bool confirm)
    {
        if (store.ToRetry() is not { } done) return "There's no earlier grilling with answers to retry. Say so.";
        var round = new GrillState
        {
            Kind = done.Kind,
            Subject = done.Subject,
            SharedFileId = done.SharedFileId,
            Audience = done.Audience,
            Tone = done.Tone,
            View = done.View,
            Facts = done.Facts,
            FactsOnly = done.FactsOnly,
            NoEvidence = done.NoEvidence,
            Notes = [.. done.Notes],
            Evidence = done.Evidence,
            RetryOf = done.Id,
            Questions = [.. done.ToRetry.Select((q, i) => new GrillQuestion
            {
                Id = i + 1, Slide = q.Slide, Kind = q.Kind, Question = q.Question, GoodAnswer = q.GoodAnswer, FollowUp = q.FollowUp,
                FactOrValue = q.FactOrValue, EvidenceIds = q.EvidenceIds, Checked = q.Checked,
            })],
        };
        if (store.Live() is { } other && !confirm)
            return $"There's a paused grilling on {other.Spoken} at question {other.Current + 1} of {other.Questions.Count}. Ask the driver whether to start the retry round anyway; "
                + "if they agree, call grill retry again with confirm true.";
        foreach (var old in store.All().Where(s => s.Status == GrillStatus.Ready)) store.Delete(old.Id);
        done.RetryOfferedIn ??= position().JourneyId;
        // The retried questions are done with: a later retry comes from the new round's answers.
        foreach (var q in done.ToRetry.ToList()) q.Verdict = q.Verdict == GrillVerdict.Weak ? "weak, retried" : "partial, retried";
        store.Save(done);
        store.Save(round);
        return Start(round, confirm);
    }

    string Next(string? verdict, string? said, bool drifted)
    {
        if (store.Live() is not { } s) return NoneLive();
        if (s.Status != GrillStatus.Active) return $"The grilling on {s.Spoken} is paused. Call grill resume if the driver wants to carry on.";
        if (s.Question is { } q)
        {
            q.Verdict = GrillVerdict.All.Contains(verdict?.ToLowerInvariant()) ? verdict!.ToLowerInvariant() : GrillVerdict.Partial;
            if (!string.IsNullOrWhiteSpace(said)) q.Said = said.Trim();
        }
        var offer = drifted ? Drift(s) : null;
        s.Current++;
        store.Save(s);
        if (s.Question is null)
            return "That was the last question. Call grill end now, and say only a word of thanks before it.";
        return (offer is null ? "" : offer + "\n") + Asking(s) + "\n" + GrillPrompts.Reminder(s);
    }

    string Resume()
    {
        if (store.Live() is not { } s)
            return store.Ready() is { } ready ? Start(ready, false) : NoneLive();
        if (s.Status == GrillStatus.Paused) Open(s);
        return $"Carrying on with the grilling on {s.Spoken}, at question {s.Current + 1} of {s.Questions.Count}.\n{GrillPrompts.RolePlay(s)}\n\n{Asking(s)}";
    }

    string End()
    {
        if (store.Live() is not { } s) return NoneLive();
        Close(s, GrillStatus.Ended);
        var where = s.Question is null ? $"all {s.Questions.Count} questions" : $"question {s.Current + 1} of {s.Questions.Count}";
        var firstSteps = s.Kind == GrillKind.Plan
            ? " Then offer once to add the first steps the driver named to their list (the notes tool), and a reminder if they want one."
            : "";
        if (!s.Questions.Any(q => q.Verdict is not null))
            return $"Ended before any answers, so there's no feedback. Say so in a few words.{firstSteps}";
        var started = feedback(s);
        return (started
            ? $"Ended after {where}. Say so, and that the {ReportName(s)} will be on their phone in a minute or two."
            : $"Ended after {where}, but the {ReportName(s)} couldn't be started (too many background jobs). Say so.") + firstSteps;
    }

    static string ReportName(GrillState s) => s.Kind switch
    {
        GrillKind.Opinion => "argument map",
        GrillKind.Plan => "plan check",
        _ => "feedback",
    };

    /// <summary>Counts a drift; at the third, once, the voice is told to offer a pause.</summary>
    string? Drift(GrillState s)
    {
        s.Drifts++;
        string? offer = null;
        if (s.Drifts >= DriftsBeforeOffer && !s.PauseOffered)
        {
            s.PauseOffered = true;
            offer = "That's the third time the driver has drifted: ask once, kindly, whether to pause the grilling for now; if they agree, call grill pause. Don't ask again.";
        }
        store.Save(s);
        return offer;
    }

    string WithLive(Func<GrillState, string> act) => store.Live() is { } s ? act(s) : NoneLive();

    string NoneLive() => store.ToRetry() is { } done
        ? $"No grilling is going on. The last one, on {done.Spoken}, has {done.ToRetry.Count()} questions to retry (grill retry)."
        : "No grilling is going on. To start one, ask Litos to prepare it with ask_litos.";

    static string Asking(GrillState s) => GrillPrompts.Asking(s, s.Question!);

    /// <summary>Begins or carries on: the answers from here on are this grilling's.</summary>
    void Open(GrillState s)
    {
        var (journey, last) = position();
        s.Status = GrillStatus.Active;
        s.Ranges.Add(new GrillRange { JourneyId = journey, FromSeq = last });
        store.Save(s);
    }

    void Close(GrillState s, string status)
    {
        var (journey, last) = position();
        if (s.Ranges.LastOrDefault() is { ToSeq: null } open)
            open.ToSeq = open.JourneyId == journey ? last : null; // a range left open by a drive that stopped stays open-ended: all its lines
        s.Status = status;
        store.Save(s);
    }

    static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool Bool(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b));
}
