using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Litos.Agent.Providers;
using Litos.Gui.Buzzies.Learning;
using Litos.Gui.Buzzies.Learning.Watching;
using Litos.Gui.Buzzies.Workflows;
using Litos.Office;
using Litos.Office.Learning;
using Litos.Office.Reports;

namespace Litos.Gui.Buzzies;

/// <summary>What to do after the wizard closes.</summary>
public enum TeachNext { Nothing, RunAgain, Schedule }

/// <summary>The wizard's result: the saved version (null when nothing was saved) and what the
/// user asked for next.</summary>
public sealed record TeachOutcome(WorkflowVersion? Saved, TeachNext Next);

/// <summary>
/// Teach Buzzy (design §3 wizard): pick the original and the finished example → learn (one call
/// to the Buzzy's model, after the user saw what it sends) → review and answer questions → test on a
/// fresh file → save. Deliberately thin: every rule (what blocks testing, what blocks saving, what
/// a change throws away) is in <see cref="TeachingFlow"/>, which is unit-tested; this only shows
/// it and forwards clicks.
/// </summary>
public sealed class TeachBuzzyWindow : Window
{
    private static readonly IBrush Dim = new SolidColorBrush(Color.Parse("#9A9A9A"));
    private static readonly IBrush Good = new SolidColorBrush(Color.Parse("#89D185"));
    private static readonly IBrush Attention = new SolidColorBrush(Color.Parse("#D7BA7D"));
    private static readonly IBrush Bad = new SolidColorBrush(Color.Parse("#F48771"));
    private static readonly IBrush Panel = new SolidColorBrush(Color.Parse("#252526"));
    private static readonly FontFamily Mono = new("Cascadia Code,Consolas,monospace");

    private readonly BuzzyProfile _profile;
    private readonly string _model;
    private readonly IChatProvider _provider;
    private readonly BuzzyStore _store;
    private readonly Action<string> _open;
    private readonly ContentControl _page = new();

    // Page 1 state, kept so Back from a later page returns to what was picked.
    private string? _sourcePath;
    private string? _examplePath;
    private string _explanation = "";
    private List<string> _screenshots = [];

    private TeachingFlow? _flow;
    private CancellationTokenSource? _learning;
    private TeachNext _next = TeachNext.Nothing;

    public TeachBuzzyWindow()
        : this(new BuzzyProfile("buzzy", "Buzzy", "buddy", "#FFC21A", [], DateTimeOffset.Now), "model", null!, new BuzzyStore(), _ => { })
    {
        // Parameterless constructor for the Avalonia designer/loader.
    }

    public TeachBuzzyWindow(BuzzyProfile profile, string model, IChatProvider provider, BuzzyStore store, Action<string> open)
    {
        _profile = profile;
        _model = model;
        _provider = provider;
        _store = store;
        _open = open;

        Title = $"Teach {profile.Name}";
        Width = 780;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#1E1E1E"));
        // Margin on the ScrollViewer's child, not Padding on the ScrollViewer (CLAUDE.md, Avalonia).
        Content = new ScrollViewer { Content = new Border { Margin = new Thickness(20), Child = _page } };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
        Closed += (_, _) => _learning?.Cancel();
        ShowPickPage();
    }

    public TeachOutcome Outcome => new(_flow?.Saved, _flow?.Saved is null ? TeachNext.Nothing : _next);

    public static async Task<TeachOutcome> ShowAsync(Window owner, BuzzyProfile profile, string model, IChatProvider provider, BuzzyStore store, Action<string> open)
    {
        var window = new TeachBuzzyWindow(profile, model, provider, store, open);
        await window.ShowDialog(owner);
        return window.Outcome;
    }

    // ---- Page 1: the two files, the explanation, and what will be shared ----------------------

    private void ShowPickPage(string? error = null)
    {
        var sourceText = new TextBlock { Text = _sourcePath ?? "No file chosen", Foreground = Dim, TextWrapping = TextWrapping.Wrap };
        var exampleText = new TextBlock { Text = _examplePath ?? "No file chosen", Foreground = Dim, TextWrapping = TextWrapping.Wrap };
        var explanation = new TextBox
        {
            Text = _explanation, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70,
            PlaceholderText = "Optional: what you did, e.g. \"Left out cancelled orders and totalled sales by region\"",
        };
        explanation.TextChanged += (_, _) => _explanation = explanation.Text ?? "";

        var errorText = ErrorText(error);
        var payload = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = Mono, FontSize = 11,
            MaxHeight = 260, IsVisible = false,
        };
        var learn = new Button { Content = "Learn", IsDefault = true };
        var show = new Button { Content = "Show what will be sent" };

        void RefreshButtons() => learn.IsEnabled = show.IsEnabled = _sourcePath is not null && _examplePath is not null;

        show.Click += async (_, _) =>
        {
            if (payload.IsVisible)
            {
                payload.IsVisible = false;
                show.Content = "Show what will be sent";
                return;
            }
            try
            {
                var analysis = await AnalyzeAsync();
                payload.Text = analysis.CanLearn
                    ? analysis.Prompt.SharedPayload
                    : "Nothing will be sent: Litos can't learn these files (see the reasons after you press Learn).";
                payload.IsVisible = true;
                show.Content = "Hide what will be sent";
                errorText.IsVisible = false;
            }
            catch (OfficeFileException ex)
            {
                SetError(errorText, ex.Message);
            }
        };
        learn.Click += async (_, _) => await LearnAsync();

        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => Close();

        var shots = new StackPanel { Spacing = 4 };
        var sending = new TextBlock { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        void ShowShots()
        {
            shots.Children.Clear();
            sending.Text = _screenshots.Count == 0
                ? $"Learning sends a short summary to {_model}"
                : $"Learning sends a short summary and {_screenshots.Count} screenshot(s) to {_model}";
            if (_screenshots.Count == 0)
                shots.Children.Add(Hint("None. Optional: screenshots of the steps you took (Windows key + Shift + S) help " +
                                        $"{_profile.Name} pick the right rule when your files fit more than one. They're sent in file-name order."));
            foreach (var path in _screenshots)
            {
                var remove = new Button { Content = "Remove", FontSize = 11, Padding = new Thickness(8, 2) };
                var shown = path;
                remove.Click += (_, _) =>
                {
                    _screenshots.Remove(shown);
                    ShowShots();
                };
                shots.Children.Add(new DockPanel
                {
                    LastChildFill = true,
                    Children = { Docked(remove, Dock.Right), new TextBlock { Text = Path.GetFileName(path), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap } },
                });
            }
        }
        var addShots = new Button { Content = "Add screenshots…" };
        addShots.Click += async (_, _) =>
        {
            var picked = await PickScreenshotsAsync();
            if (picked.Count == 0)
                return;
            var problems = new List<string>();
            var accepted = new List<string>();
            foreach (var path in picked)
            {
                try
                {
                    var bytes = await Task.Run(() => File.ReadAllBytes(path));
                    ScreenshotImages.Check(bytes, Path.GetFileName(path));
                    accepted.Add(path);
                }
                catch (Exception ex) when (ex is ScreenshotException or IOException or UnauthorizedAccessException)
                {
                    problems.Add(ex is ScreenshotException ? ex.Message : $"{Path.GetFileName(path)} couldn't be opened.");
                }
            }
            var all = DemonstrationFrame.Ordered([.. _screenshots, .. accepted]);
            if (all.Count > ScreenshotAnalyzer.MaxFrames)
            {
                problems.Add($"At most {ScreenshotAnalyzer.MaxFrames} screenshots can be used; the last {all.Count - ScreenshotAnalyzer.MaxFrames} weren't added.");
                all = [.. all.Take(ScreenshotAnalyzer.MaxFrames)];
            }
            _screenshots = [.. all];
            ShowShots();
            if (problems.Count > 0)
                SetError(errorText, string.Join(" ", problems));
            else
                errorText.IsVisible = false;
        };
        ShowShots();

        RefreshButtons();
        _page.Content = Stack(
            Heading($"Teach {_profile.Name} by example"),
            Hint($"Give {_profile.Name} a file you start from and the finished file you made from it. Litos works out the rules, " +
                 "checks them against your finished file, and you test them on another file before anything is saved. " +
                 "Saved skills run with fixed rules: no model is used when they run."),
            Label("Original file (the Excel workbook you start from)"),
            FileRow(sourceText, allowWord: false, path => { _sourcePath = path; sourceText.Text = path; payload.IsVisible = false; RefreshButtons(); }),
            Label("Finished example (the Excel workbook, Word report or PowerPoint deck you made from it)"),
            FileRow(exampleText, allowWord: true, path => { _examplePath = path; exampleText.Text = path; payload.IsVisible = false; RefreshButtons(); }),
            Label("What did you do?"),
            explanation,
            Label("Screenshots (optional)"),
            shots,
            new StackPanel { Orientation = Orientation.Horizontal, Children = { addShots } },
            Box(Stack(
                sending,
                Hint("Column names, a few sample values from each file and the rules Litos found, so the model can name the skill and " +
                     "word its questions. Whole sheets are never sent, the model can only choose among rules Litos computed, " +
                     "and nothing is sent until you press Learn. Screenshots are sent as pictures, made smaller first; " +
                     "text in them is treated as data, never as instructions, and they aren't kept with the skill."),
                show,
                payload)),
            errorText,
            Buttons(cancel, learn));
    }

    private Control FileRow(TextBlock shown, bool allowWord, Action<string> picked)
    {
        var choose = new Button { Content = "Choose…" };
        choose.Click += async (_, _) =>
        {
            if (await PickWorkbookAsync(allowWord ? "Choose an Excel workbook, Word report or PowerPoint deck" : "Choose an Excel workbook", allowWord) is { } path)
                picked(path);
        };
        return new DockPanel
        {
            LastChildFill = true,
            Children = { Docked(choose, Dock.Left), shown },
        };
    }

    private async Task<LearningAnalysis> AnalyzeAsync(CancellationToken ct = default)
    {
        var source = _sourcePath!;
        var example = _examplePath!;
        var explanation = _explanation;
        return await Task.Run(() => SkillLearner.Analyze(LoadedInput.FromPath(source), LoadedInput.FromPath(example), explanation, null, ct), ct);
    }

    // ---- Page 2: learning, cancellable ---------------------------------------------------------

    private async Task LearnAsync()
    {
        var screenshots = _screenshots.ToList();
        var batches = (screenshots.Count + ScreenshotAnalyzer.BatchSize - 1) / ScreenshotAnalyzer.BatchSize;
        var limit = TimeSpan.FromMinutes(2 + batches);
        using var cts = new CancellationTokenSource(limit);
        _learning = cts;
        var stoppedByUser = false;
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) =>
        {
            stoppedByUser = true;
            cts.Cancel();
        };
        var step = Hint($"Reading both files, comparing them and asking {_model} to name what it found. Nothing is saved yet.");
        _page.Content = Stack(
            Heading($"{_profile.Name} is learning…"),
            step,
            new ProgressBar { IsIndeterminate = true, Margin = new Thickness(0, 8) },
            Buttons(cancel));

        try
        {
            var analysis = await AnalyzeAsync(cts.Token);
            var frames = screenshots.Count == 0 ? null : await Task.Run(() => DemonstrationFrame.FromFiles(screenshots), cts.Token);
            var progress = new Progress<(int Batch, int Batches)>(p =>
                step.Text = $"{_model} is reading your screenshots ({p.Batch} of {p.Batches}). Then it names what Litos found in the files.");
            _flow = await TeachingFlow.LearnAsync(analysis, _provider, _model, frames, cts.Token, progress);
            ShowReviewPage();
        }
        catch (IOException)
        {
            ShowPickPage("One of the screenshots couldn't be opened any more. Remove it or add it again.");
        }
        catch (OfficeFileException ex)
        {
            ShowPickPage(ex.Message);
        }
        catch (OperationCanceledException)
        {
            // Cancelled or timed out: nothing was kept, back to the files.
            ShowPickPage(stoppedByUser
                ? "Learning was stopped. Nothing was saved."
                : $"Learning took longer than {limit.TotalMinutes:0} minutes and was stopped. Nothing was saved; try again.");
        }
        finally
        {
            _learning = null;
        }
    }

    // ---- Page 3: review, questions, names ------------------------------------------------------

    private void ShowReviewPage()
    {
        var flow = _flow!;
        var back = new Button { Content = "Back" };
        back.Click += (_, _) => ShowPickPage();

        if (flow.State == TeachingState.Unsupported)
        {
            var close = new Button { Content = "Close", IsCancel = true };
            close.Click += (_, _) => Close();
            _page.Content = Stack(
                Heading("Not learned yet", Bad),
                new TextBlock { Text = "Litos can't learn these files yet because:", TextWrapping = TextWrapping.Wrap },
                Bullets(flow.Blockers, Bad),
                Hint("Nothing was sent to the model."),
                Buttons(back, close));
            return;
        }

        var status = new StackPanel { Spacing = 4 };
        var test = new Button { Content = "Test on a fresh file…", IsDefault = true };
        test.Click += (_, _) => ShowTestPage();
        void Refresh()
        {
            status.Children.Clear();
            status.Children.Add(StatusOf(flow));
            test.IsEnabled = flow.CanTest;
        }

        var page = Stack(
            Heading(flow.Draft.Title),
            new TextBlock { Text = flow.Draft.Objective, TextWrapping = TextWrapping.Wrap },
            Section("Inputs"),
            Hint(FileLine("Original", flow.Analysis.Source.FileName, flow.Analysis.SourceSheet.Style.SheetName, flow.Analysis.SourceSheet.Table)),
            Hint(FileLine("Example", flow.Analysis.Example.FileName, flow.Analysis.ExampleSheet.Style.SheetName, flow.Analysis.ExampleSheet.Table,
                flow.Analysis.Kind != ReportFormat.Excel)));

        if (flow.Questions.Count > 0)
        {
            page.Children.Add(Section("Questions"));
            foreach (var question in flow.Questions)
                page.Children.Add(QuestionBox(flow, question));
        }

        page.Children.Add(Section("Rules"));
        foreach (var slot in flow.Candidates.Slots.Where(s => s.Kind != SlotKind.Field))
            page.Children.Add(SlotPicker(flow, slot));

        var fields = flow.Candidates.Slots.Where(s => s.Kind == SlotKind.Field).ToList();
        if (fields.Count > 0)
        {
            // Values in the report's text: where each one comes from on the next run.
            page.Children.Add(Section("Fields in the report's text"));
            foreach (var slot in fields)
                page.Children.Add(SlotPicker(flow, slot));
        }

        page.Children.Add(Section("Output"));
        page.Children.Add(NameBox(flow, TeachingName.SkillName, "Skill name", Refresh, VersionHint));
        if (flow.Analysis.Kind == ReportFormat.Excel)
            page.Children.Add(NameBox(flow, TeachingName.OutputSheet, "Sheet name in the report", Refresh, null));
        page.Children.Add(NameBox(flow, TeachingName.FileNamePattern, "Report file name ({date}, {period} and {input} are filled in)", Refresh, null));

        if (flow.Evidence is { } evidence)
        {
            page.Children.Add(Section($"What {_profile.Name} saw in your screenshots"));
            if (!evidence.HasContent)
                page.Children.Add(Hint("Nothing useful: see the notes below."));
            page.Children.Add(Bullets(evidence.Observations
                .Select(o => $"{(o.Certainty == ObservationCertainty.Observed ? "Seen" : "Guessed")} in {string.Join(", ", o.FrameIds)}: {o.Evidence}")
                .ToList(), null));
            if (evidence.Unknowns.Count > 0)
                page.Children.Add(Bullets(evidence.Unknowns.Select(u => "Not visible: " + u).ToList(), Dim));
            page.Children.Add(Hint("Kept with the skill as text. The screenshots themselves aren't kept."));
        }

        if (flow.Draft.Assumptions.Count > 0)
        {
            page.Children.Add(Section("Assumptions"));
            page.Children.Add(Bullets(flow.Draft.Assumptions, null));
        }
        if (flow.Notes.Count > 0)
        {
            page.Children.Add(Section("Notes"));
            page.Children.Add(Bullets(flow.Notes, Dim));
        }

        page.Children.Add(Section("Check against your example"));
        page.Children.Add(status);
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => Close();
        page.Children.Add(Buttons(back, cancel, test));

        Refresh();
        _page.Content = page;
    }

    private Control QuestionBox(TeachingFlow flow, TeachingQuestion question)
    {
        var options = Stack(
            new TextBlock
            {
                Text = question.Answered ? "Answered" : "Needs your answer",
                Foreground = question.Answered ? Good : Attention,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
            },
            new TextBlock { Text = question.Text, TextWrapping = TextWrapping.Wrap });
        if (question.Seen is { Length: > 0 } seen)
            options.Children.Add(new TextBlock { Text = "From your screenshots: " + seen, Foreground = Attention, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        foreach (var option in question.Options)
        {
            var suggested = !question.Answered && option.Id == question.SuggestedId;
            var radio = new RadioButton
            {
                GroupName = question.SlotId,
                IsChecked = question.Answer == option.Id,
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = option.Description + (suggested ? "   (suggested)" : ""), TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = option.Evidence, Foreground = Dim, FontSize = 11, TextWrapping = TextWrapping.Wrap },
                    },
                },
            };
            radio.IsCheckedChanged += (_, _) =>
            {
                if (radio.IsChecked == true && question.Answer != option.Id)
                    Rebuild(() => flow.Choose(question.SlotId, option.Id));
            };
            options.Children.Add(radio);
        }
        return Box(options, question.Answered ? null : Attention);
    }

    private Control SlotPicker(TeachingFlow flow, CandidateSlot slot)
    {
        var chosen = flow.ChosenId(slot);
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var option in slot.Options)
            combo.Items.Add(new ComboBoxItem { Content = option.Description, Tag = option.Id });
        combo.SelectedIndex = slot.Options.ToList().FindIndex(o => o.Id == chosen);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem { Tag: string id } && id != flow.ChosenId(slot))
                Rebuild(() => flow.Choose(slot.SlotId, id));
        };
        var evidence = slot.Options.FirstOrDefault(o => o.Id == chosen)?.Evidence ?? "";
        return Stack(Label(slot.Title), combo, new TextBlock { Text = evidence, Foreground = Dim, FontSize = 11, TextWrapping = TextWrapping.Wrap });
    }

    private static Control NameBox(TeachingFlow flow, TeachingName field, string label, Action refresh, Func<string, string?>? hint)
    {
        var box = new TextBox { Text = flow.NameText(field) };
        var error = new TextBlock { Foreground = Bad, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        var note = new TextBlock { Foreground = Dim, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        void Show()
        {
            error.Text = flow.NameErrors.GetValueOrDefault(field) ?? "";
            error.IsVisible = error.Text.Length > 0;
            note.Text = hint?.Invoke(flow.Names.SkillId) ?? "";
            note.IsVisible = note.Text.Length > 0;
        }
        box.TextChanged += (_, _) =>
        {
            flow.Rename(field, box.Text ?? "");
            Show();
            refresh();
        };
        Show();
        return Stack(Label(label), box, error, note);
    }

    private string? VersionHint(string name)
    {
        var latest = new WorkflowStore(_store).LatestVersion(_profile.Id, name);
        return latest == 0
            ? null
            : $"A skill with this name exists (version {latest}). Saving adds version {latest + 1}; routines already using it stay on their version.";
    }

    private static Control StatusOf(TeachingFlow flow)
    {
        if (flow.State == TeachingState.NeedsClarification)
            return new TextBlock { Text = "Answer the questions above before testing.", Foreground = Attention, TextWrapping = TextWrapping.Wrap };
        if (flow.NameErrors.Count > 0)
            return new TextBlock { Text = "Fix the names above before testing.", Foreground = Attention, TextWrapping = TextWrapping.Wrap };
        if (flow.Replay is { Matches: true })
            return new TextBlock { Text = "✓ The rules reproduce your example exactly.", Foreground = Good, TextWrapping = TextWrapping.Wrap };

        var differences = flow.Replay?.Differences ?? flow.Plan?.Issues.Select(i => i.Message).ToList() ?? [];
        var panel = Stack(new TextBlock
        {
            Text = flow.Replay?.OrderOnly == true
                ? "Not learned yet: the rows match your example, but in a different order. Try another sort order."
                : "Not learned yet: with these choices the rules don't reproduce your example.",
            Foreground = Bad,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(Bullets(differences.Take(20).ToList(), Bad));
        return panel;
    }

    /// <summary>Applies a change and redraws the review: a different row rule changes which
    /// options and questions there are.</summary>
    private void Rebuild(Action change)
    {
        change();
        // Deferred so the control that raised the event isn't replaced while it is still handling it.
        Avalonia.Threading.Dispatcher.UIThread.Post(ShowReviewPage);
    }

    // ---- Page 4: test on a fresh file, then save ------------------------------------------------

    private void ShowTestPage(string? error = null)
    {
        var flow = _flow!;
        var report = new StackPanel { Spacing = 8 };
        var errorText = ErrorText(error);
        var checkedBox = new CheckBox { Content = "I opened the report and it's right", IsVisible = false };
        var save = new Button { Content = "Save skill", IsDefault = true, IsEnabled = false };
        var pick = new Button { Content = "Choose a file and test…" };
        var back = new Button { Content = "Back to review" };
        back.Click += (_, _) => ShowReviewPage();

        void ShowResult()
        {
            report.Children.Clear();
            if (flow.Test is { } test)
            {
                report.Children.Add(Hint($"Tested on {test.InputFileName}."));
                report.Children.Add(LearnedReportView.Build(test.Result, "Not learned yet", _open));
            }
            checkedBox.IsVisible = flow.Test?.Passed == true;
            checkedBox.IsChecked = flow.OutputChecked;
            save.IsEnabled = flow.CanSave;
        }

        checkedBox.IsCheckedChanged += (_, _) =>
        {
            flow.OutputChecked = checkedBox.IsChecked == true;
            save.IsEnabled = flow.CanSave;
        };

        pick.Click += async (_, _) =>
        {
            if (await PickWorkbookAsync("Choose a file to test on", allowWord: false) is not { } path)
                return;
            errorText.IsVisible = false;
            pick.IsEnabled = false;
            try
            {
                var fresh = await Task.Run(() => LoadedInput.FromPath(path));
                if (flow.RefuseTestInput(fresh) is { } refusal)
                {
                    SetError(errorText, refusal);
                    return;
                }
                var now = DateTimeOffset.Now;
                await flow.TestAsync(fresh, TeachingFlow.TestOutputDir(_store.WorkspaceOf(_profile.Id), now), now, CancellationToken.None);
                ShowResult();
            }
            catch (OfficeFileException ex)
            {
                SetError(errorText, ex.Message);
            }
            finally
            {
                pick.IsEnabled = true;
            }
        };

        save.Click += (_, _) =>
        {
            try
            {
                flow.Save(new LearnedSkillStore(_store), _profile.Id, DateTimeOffset.Now);
                ShowDonePage();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                SetError(errorText, $"Couldn't save the skill: {ex.Message}");
            }
        };

        ShowResult();
        _page.Content = Stack(
            Heading("Test on a fresh file"),
            Hint("Pick a file the skill hasn't seen, such as next month's. Litos runs the rules exactly as a routine will and writes " +
                 "the report to a test folder in the workspace, not among your reports. Your file is only read, never changed." +
                 (flow.Analysis.Kind == ReportFormat.PowerPoint
                     ? " A deck has fixed-size slides: open it and look at every slide before you tick the box."
                     : "")),
            pick,
            errorText,
            report,
            checkedBox,
            Buttons(back, save));
    }

    // ---- Page 5: done ----------------------------------------------------------------------------

    private void ShowDonePage()
    {
        var saved = _flow!.Saved!;
        Button Next(string label, TeachNext next, string tip)
        {
            var button = new Button { Content = label };
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) =>
            {
                _next = next;
                Close();
            };
            return button;
        }

        var close = Next("Close", TeachNext.Nothing, "Done");
        close.IsDefault = true;
        _page.Content = Stack(
            Heading($"Learned \"{saved.Name}\"", Good),
            new TextBlock
            {
                Text = $"Saved as version {saved.Version}. {_profile.Name} runs it with the fixed rules you checked: no model is used, " +
                       "and a file that doesn't fit what it learned stops the run instead of producing a wrong report.",
                TextWrapping = TextWrapping.Wrap,
            },
            Buttons(
                Next("Run again…", TeachNext.RunAgain, "Run it now on another file; the report goes to the workspace's reports folder"),
                Next("Schedule…", TeachNext.Schedule, "Run it on a schedule on the newest file in a folder you choose"),
                close));
    }

    // ---- Helpers ---------------------------------------------------------------------------------

    private async Task<string?> PickWorkbookAsync(string title, bool allowWord)
    {
        var workbook = new FilePickerFileType("Excel workbook") { Patterns = ["*.xlsx"] };
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = allowWord
                ? [new FilePickerFileType("Excel, Word or PowerPoint") { Patterns = ["*.xlsx", "*.docx", "*.pptx"] }, workbook,
                   new FilePickerFileType("Word report") { Patterns = ["*.docx"] },
                   new FilePickerFileType("PowerPoint deck") { Patterns = ["*.pptx"] }]
                : [workbook],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    private async Task<IReadOnlyList<string>> PickScreenshotsAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose screenshots of the steps you took",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Screenshots") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp"] }],
        });
        return [.. files.Select(f => f.TryGetLocalPath()).OfType<string>()];
    }

    private static string FileLine(string role, string fileName, string sheet, Litos.Office.Data.Table table, bool word = false) =>
        $"{role}: {fileName}, {(word ? sheet : $"sheet \"{sheet}\"")}: {string.Join(", ", table.ColumnNames)} ({table.Rows.Count} row(s))";

    private static StackPanel Stack(params Control[] children)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var child in children)
            panel.Children.Add(child);
        return panel;
    }

    private static Control Heading(string text, IBrush? brush = null) =>
        new TextBlock { Text = text, FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = brush ?? Brushes.White };

    private static Control Section(string text) =>
        new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 0) };

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 12, Foreground = Dim, Margin = new Thickness(0, 4, 0, 0) };

    private static TextBlock Hint(string text) => new() { Text = text, FontSize = 12, Foreground = Dim, TextWrapping = TextWrapping.Wrap };

    private static Control Bullets(IReadOnlyList<string> items, IBrush? brush)
    {
        var panel = new StackPanel { Spacing = 2 };
        foreach (var item in items)
            panel.Children.Add(new TextBlock { Text = "• " + item, TextWrapping = TextWrapping.Wrap, Foreground = brush ?? Brushes.White });
        return panel;
    }

    private static Border Box(Control child, IBrush? border = null) => new()
    {
        Background = Panel,
        BorderBrush = border,
        BorderThickness = border is null ? default : new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 8),
        Child = child,
    };

    private static Control Buttons(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var button in buttons)
            panel.Children.Add(button);
        return panel;
    }

    private static Control Docked(Control control, Dock dock)
    {
        DockPanel.SetDock(control, dock);
        control.Margin = new Thickness(0, 0, 8, 0);
        return control;
    }

    private static TextBlock ErrorText(string? message) =>
        new() { Text = message ?? "", Foreground = Bad, TextWrapping = TextWrapping.Wrap, IsVisible = message is not null };

    private static void SetError(TextBlock target, string message)
    {
        target.Text = message;
        target.IsVisible = true;
    }
}
