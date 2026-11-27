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
                await RunLearnedAgainAsync(profile, saved);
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
    private async Task RunLearnedAgainAsync(BuzzyProfile profile, WorkflowVersion saved)
    {
        var learned = new LearnedSkillStore(Buzzies).Load(profile.Id, saved.Name, saved.Version);
        if (learned.Skill is not { } skill)
        {
            AddToolLine(learned.Error ?? $"\"{saved.Name}\" version {saved.Version} isn't a learned skill.");
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Run \"{saved.Name}\" on…",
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
            MarkProcessedForSkill(profile.Id, saved.Name, input.Sha256, path, now);
            AddToolLine($"\"{saved.Name}\" on {input.FileName}: {result.Summary}");
        }
        else
        {
            AddToolLine($"\"{saved.Name}\" on {input.FileName} wrote no report: {result.Summary}");
        }
        await LearnedReportView.ShowAsync(this, $"{saved.Name} on {input.FileName}", result, TryLaunch);
    }

    private void MarkProcessedForSkill(string buzzyId, string skillName, string sha256, string path, DateTimeOffset now)
    {
        if (_routines is null)
            return;
        foreach (var routine in _routines.Database.ListRoutines(buzzyId).Where(r => r.SkillName == skillName && r.UsesInputFolder))
            _routines.Database.MarkProcessed(routine.Id, sha256, path, null, now);
    }
}
