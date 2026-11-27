using Litos.Gui.Buzzies.Learning;
using Litos.Office;
using Litos.Office.Exec;

namespace Litos.Gui.Buzzies.Routines;

/// <summary>
/// Runs a learned Excel workflow with no model at all (design §3 LearnedWorkflowRunner, decision 3:
/// a scheduled run uses no model). It re-resolves the watched folder through the workspace guard on
/// every run, picks the one file with <see cref="RoutineInputSelector"/>, and hands it to
/// <see cref="OfficeWorkflowRunner"/>, which publishes only when every check passes. A file is
/// marked processed on success only, so a failed file is picked up again once it is fixed.
/// </summary>
public static class LearnedWorkflowRunner
{
    public static async Task<RunOutcome> RunAsync(
        RunRequest request,
        BuzzyStore store,
        LearnedSkill skill,
        BuzzyDb? database,
        DateTimeOffset now,
        OfficeLimits? limits = null,
        CancellationToken ct = default)
    {
        var routine = request.Routine;
        var profile = request.Profile;
        var workspace = store.WorkspaceOf(profile.Id);

        if (database is null)
            return Failed(RunStatus.Failed, "This routine needs Litos's routines database, which isn't available in this window.");

        var resolution = WorkspacePathGuard.Resolve(workspace, profile.Folders, routine.InputFolder ?? "", WorkspacePathGuard.Access.Read);
        if (!resolution.IsAllowed)
            return Failed(RunStatus.Failed, resolution.Error!);

        var spec = routine.Input;
        var selection = RoutineInputSelector.Select(resolution.FullPath, spec, sha => database.IsProcessed(routine.Id, sha), limits);
        switch (selection.Kind)
        {
            case InputSelectionKind.Error:
                return Failed(RunStatus.Failed, selection.Error!);
            case InputSelectionKind.None:
                return Failed(RunStatus.Skipped, $"No new file matching \"{spec.EffectivePattern}\" in {resolution.FullPath}.");
            case InputSelectionKind.Ambiguous:
                var listed = string.Join(", ", selection.Names.Take(5));
                var more = selection.Names.Count > 5 ? $" and {selection.Names.Count - 5} more" : "";
                return Failed(RunStatus.Failed,
                    $"There are {selection.Names.Count} files matching \"{spec.EffectivePattern}\" in {resolution.FullPath}: "
                    + $"{listed}{more}. Move or delete the extras, or run one by hand.");
        }

        var outputDir = Path.Combine(workspace, "reports");
        var runner = new RunInputs(skill.Plan, skill.Validation, skill.Template, skill.Layout, selection.Bytes!,
            Path.GetFileName(selection.Path!), outputDir, now, limits);

        // The routine's own time limit, applied here so the model-free path is bounded like any other run.
        using var timeLimit = new CancellationTokenSource(TimeSpan.FromMinutes(Math.Max(1, routine.MaxMinutes)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeLimit.Token);

        RunResult result;
        try
        {
            // The report is written on the thread pool: parsing, arithmetic and hashing must never
            // block the scheduler's thread.
            result = await Task.Run(() => OfficeWorkflowRunner.Run(runner, linked.Token), linked.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Failed(RunStatus.Cancelled, "Cancelled.");
        }
        catch (OperationCanceledException)
        {
            return Failed(RunStatus.Failed, $"Stopped: the run took longer than its limit of {routine.MaxMinutes} minutes.");
        }
        catch (Exception ex)
        {
            return Failed(RunStatus.Failed, ex.Message);
        }

        if (!result.Succeeded)
            return Failed(RunStatus.Failed, result.Summary);

        // Marked only now, so a failure above leaves the file to be tried again.
        database.MarkProcessed(routine.Id, selection.Sha256!, selection.Path!, request.SessionId, now);

        var output = BuzzyRunExecutor.ShowablePath(workspace, result.OutputPath!);
        return new RunOutcome(RunStatus.Succeeded, result.Summary, null, 0, 0, output is null ? [] : [output]);
    }

    private static RunOutcome Failed(RunStatus status, string message) => new(status, null, message, 0, 0, []);
}
