using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Litos.Gui.Buzzies;
using Litos.Gui.Buzzies.Learning;
using Litos.Gui.Buzzies.Routines;
using Litos.Gui.Buzzies.Workflows;
using Litos.Office;
using Litos.Office.Exec;

namespace Litos.Gui;

/// <summary>
/// Teach Buzzy (LearningBuzzies_ExcelDesign.md §3): the Buzzy menu's "Teach Buzzy…" opens the
/// wizard on the Buzzy's own model; once a skill is saved, Run again… runs it on a picked file with
/// no model, and Schedule… opens the routine editor pinned to the saved version.
/// </summary>
public sealed partial class MainWindow
{
    private async Task TeachBuzzyAsync(BuzzyProfile profile)
    {
        profile = Buzzies.Get(profile.Id) ?? profile;
        var model = BuzzyModels.Resolve(profile.Model, _session.Model);
        if (string.IsNullOrEmpty(model))
        {
            AddToolLine(NoModelSelectedMessage);
            return;
        }

        var outcome = await TeachBuzzyWindow.ShowAsync(this, profile, model, _session.ChatProvider, Buzzies, TryLaunch);
        if (outcome.Saved is not { } saved)
            return;

        AddToolLine($"{profile.Name} learned \"{saved.Name}\" (version {saved.Version}). It runs with fixed rules and no model; " +
                    "repeat it from Routines, or teach it again to change it.");
        switch (outcome.Next)
        {
            case TeachNext.RunAgain:
                await RunLearnedAgainAsync(profile, saved.Name, saved.Version);
                break;
            case TeachNext.Schedule:
                await RepeatAsync(profile, "", saved);
                break;
        }
    }

    /// <summary>Runs a saved learned skill now, on a file the user picks (an explicit choice, so no
    /// folder grant is needed). The report goes to the workspace's reports folder, like a routine's,
    /// and the file is marked processed for this skill's folder routines so a scheduled run doesn't
    /// make the same report again.</summary>
    private async Task RunLearnedAgainAsync(BuzzyProfile profile, string name, int version)
    {
        var learned = new LearnedSkillStore(Buzzies).Load(profile.Id, name, version);
        if (learned.Skill is not { } skill)
        {
            AddToolLine(learned.Error ?? $"\"{name}\" version {version} isn't a learned skill.");
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Run \"{name}\" on…",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Excel workbook") { Patterns = ["*.xlsx"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path)
            return;

        var now = DateTimeOffset.Now;
        RunResult result;
        LoadedInput input;
        try
        {
            input = await Task.Run(() => LoadedInput.FromPath(path));
            var workspace = Buzzies.WorkspaceOf(profile.Id);
            var inputs = new RunInputs(skill.Plan, skill.Validation, skill.Template, skill.Layout, input.Bytes, input.FileName,
                Path.Combine(workspace, "reports"), now);
            result = await Task.Run(() => OfficeWorkflowRunner.Run(inputs));
        }
        catch (OfficeFileException ex)
        {
            AddToolLine(ex.Message);
            return;
        }

        if (result.Succeeded)
        {
            MarkProcessedForSkill(profile.Id, name, input.Sha256, path, now);
            AddToolLine($"\"{name}\" on {input.FileName}: {result.Summary}");
        }
        else
        {
            AddToolLine($"\"{name}\" on {input.FileName} wrote no report: {result.Summary}");
        }
        await LearnedReportView.ShowAsync(this, $"{name} on {input.FileName}", result, TryLaunch);
    }

    /// <summary>The Buzzy menu's "Learned skills" submenu: Run again… and Forget… for each one, so a
    /// learned skill can be run or deleted after the wizard has closed.</summary>
    private void FillLearnedSkillsMenu(MenuItem parent, BuzzyProfile profile)
    {
        MenuItem Item(string header, Func<Task> action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => _ = action();
            return item;
        }

        parent.Items.Clear();
        IReadOnlyList<WorkflowSummary> skills;
        try
        {
            skills = new LearnedSkillStore(Buzzies).ListLearned(profile.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skills = [];
        }

        if (skills.Count == 0)
        {
            parent.Items.Add(new MenuItem { Header = "None yet: use Teach Buzzy…", IsEnabled = false });
            return;
        }
        foreach (var skill in skills)
        {
            var name = skill.Name;
            var version = skill.LatestVersion;
            parent.Items.Add(new MenuItem
            {
                Header = $"{name} (v{version})",
                Items =
                {
                    Item("Run again…", () => RunLearnedAgainAsync(Buzzies.Get(profile.Id) ?? profile, name, version)),
                    Item("Forget…", () => ForgetLearnedSkillAsync(Buzzies.Get(profile.Id) ?? profile, name)),
                },
            });
        }
    }

    /// <summary>Deletes a learned skill, every version of it, and the routines that run it: a
    /// routine pinned to a forgotten skill could only ever fail.</summary>
    private async Task ForgetLearnedSkillAsync(BuzzyProfile profile, string name)
    {
        var routines = _routines?.Database.ListRoutines(profile.Id).Where(r => r.SkillName == name).ToList() ?? [];
        var routineText = routines.Count switch
        {
            0 => "No routine uses it.",
            1 => $"Its routine \"{routines[0].Name}\" and that routine's history are deleted too.",
            _ => $"Its {routines.Count} routines ({string.Join(", ", routines.Select(r => $"\"{r.Name}\""))}) and their history are deleted too.",
        };
        var confirmed = await ConfirmationDialog.ShowAsync(this, $"Forget \"{name}\"?",
            $"{profile.Name} forgets every version of \"{name}\": its rules, its report template and its record of what was sent to the model. " +
            $"{routineText} Reports it already made stay in the workspace's reports folder.");
        if (!confirmed)
            return;

        try
        {
            if (_routines is not null && routines.Count > 0)
            {
                var ids = routines.Select(r => r.Id).ToHashSet();
                foreach (var run in _routines.Database.ListRecentRuns(profile.Id, 50).Where(r => r.IsActive && ids.Contains(r.RoutineId)))
                    _routines.Cancel(run.Id);
                foreach (var routine in routines)
                    _routines.Database.DeleteRoutine(routine.Id);
            }
            new LearnedSkillStore(Buzzies).Delete(profile.Id, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddToolLine($"Couldn't forget \"{name}\": {ex.Message}");
            return;
        }

        AddToolLine(routines.Count == 0
            ? $"{profile.Name} forgot \"{name}\"."
            : $"{profile.Name} forgot \"{name}\" and deleted {routines.Count} routine(s) that ran it.");
        RefreshBuzzyRowStatus(profile.Id);
    }

    private void MarkProcessedForSkill(string buzzyId, string skillName, string sha256, string path, DateTimeOffset now)
    {
        if (_routines is null)
            return;
        foreach (var routine in _routines.Database.ListRoutines(buzzyId).Where(r => r.SkillName == skillName && r.UsesInputFolder))
            _routines.Database.MarkProcessed(routine.Id, sha256, path, null, now);
    }
}
