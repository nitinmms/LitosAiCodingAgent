using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Litos.Gui.Buzzies.Learning;
using Litos.Gui.Buzzies.Routines;

namespace Litos.Gui.Buzzies;

/// <summary>
/// New or edit a routine: which Buzzy, what it should do, when, and its limits. Shows what the
/// run will be allowed to use before saving (ReadMe_Buzzies.md §1A: a routine is confirmed before
/// it is enabled). Returns the routine to save, or null when cancelled.
/// </summary>
public sealed class RoutineEditorWindow : Window
{
    private static readonly IBrush Dim = new SolidColorBrush(Color.Parse("#9A9A9A"));
    private static readonly IBrush Warn = new SolidColorBrush(Color.Parse("#F48771"));

    private static readonly string[] ScheduleLabels =
    [
        "Only when I press Run now", "Every day", "Every week", "Every few minutes (for testing)",
    ];

    private readonly Routine? _existing;

    // What the form started from: the routine being edited, or a prefilled draft (Repeat every…).
    private readonly Routine? _source;
    private readonly CheckBox _followWorkflow = new();
    private readonly IReadOnlyList<BuzzyProfile> _buzzies;
    private readonly ComboBox _buzzy = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _name = new() { PlaceholderText = "Morning research" };
    private readonly TextBox _prompt = new()
    {
        AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110, MaxHeight = 220,
        PlaceholderText = "Find new open-source models that run on a 24 GB Mac and save a short report.",
    };
    private readonly ComboBox _schedule = new() { ItemsSource = ScheduleLabels, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _time = new() { Width = 80, Text = "09:00" };
    private readonly ComboBox _day = new() { ItemsSource = Enum.GetValues<DayOfWeek>(), SelectedItem = DayOfWeek.Friday, Width = 140 };
    private readonly NumericUpDown _interval = new() { Minimum = Routine.MinIntervalMinutes, Maximum = 1440, Value = 2, Increment = 1, Width = 130, FormatString = "0" };
    private readonly NumericUpDown _maxMinutes = new() { Minimum = 1, Maximum = 120, Value = Routine.DefaultMaxMinutes, Width = 130, FormatString = "0" };
    private readonly NumericUpDown _maxTokens = new() { Minimum = 10, Maximum = 5000, Value = Routine.DefaultMaxTokens / 1000, Width = 130, FormatString = "0", Increment = 10 };
    private readonly CheckBox _catchUp = new() { Content = "If Litos was closed at the scheduled time, run once when it opens again" };
    private readonly StackPanel _whenRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _toolsText = new() { TextWrapping = TextWrapping.Wrap, Foreground = Dim, FontSize = 12 };
    private readonly TextBlock _error = new() { Foreground = Warn, TextWrapping = TextWrapping.Wrap, IsVisible = false };

    // Learned Excel routines (design §3): a watched folder, a pattern and only-unprocessed. The
    // prompt and token fields don't apply, since a learned run never calls a model.
    private readonly StackPanel _inputSection = new() { Spacing = 8, IsVisible = false };
    private readonly TextBox _inputFolder = new() { PlaceholderText = "Folder to watch, inside the workspace or a granted folder" };
    private readonly Button _pickFolder = new() { Content = "Choose…" };
    private readonly TextBox _inputPattern = new() { Width = 200, Text = RoutineInputSpec.DefaultPattern };
    private readonly CheckBox _onlyUnprocessed = new() { Content = "Skip files this routine has already done", IsChecked = true };
    private readonly TextBlock _promptLabel = Label("What should it do each time?");
    private readonly TextBlock _maxTokensLabel = Muted("thousand tokens at most");
    private readonly BuzzyStore? _store;
    private readonly bool _isLearned;

    public RoutineEditorWindow() : this(null, [], null)
    {
        // Parameterless constructor for the Avalonia designer/loader.
    }

    /// <param name="store">Used only to tell whether the routine follows a learned Excel workflow,
    /// which changes the form: a learned run has a watched folder instead of a prompt and a model.</param>
    public RoutineEditorWindow(Routine? existing, IReadOnlyList<BuzzyProfile> buzzies, string? preselectBuzzyId,
        Routine? draft = null, BuzzyStore? store = null)
    {
        _existing = existing;
        _source = existing ?? draft;
        _buzzies = buzzies;
        _store = store;
        _isLearned = store is not null && _source is { FollowsWorkflow: true } follows
            && new LearnedSkillStore(store).IsLearned(follows.BuzzyId, follows.SkillName!, follows.SkillVersion!.Value);
        Title = existing is null ? "New routine" : $"Edit routine — {existing.Name}";
        Width = 660;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#1E1E1E"));

        _buzzy.ItemsSource = buzzies.Select(b => b.Name).ToList();
        var selectedId = _source?.BuzzyId ?? preselectBuzzyId;
        _buzzy.SelectedIndex = Math.Max(0, buzzies.ToList().FindIndex(b => b.Id == selectedId));
        _buzzy.IsEnabled = _source is null;
        _buzzy.SelectionChanged += (_, _) => RefreshTools();

        _followWorkflow.IsVisible = _source?.FollowsWorkflow == true;
        _followWorkflow.IsChecked = _followWorkflow.IsVisible;
        _followWorkflow.Content = _source?.FollowsWorkflow == true
            ? _isLearned
                ? $"Run the learned workflow \"{_source.SkillName}\" (version {_source.SkillVersion}) each time. "
                  + "Its fixed rules are applied with no AI model, so this costs nothing to run."
                : $"Follow the saved workflow \"{_source.SkillName}\" (version {_source.SkillVersion}) each time"
            : null;
        if (_source is { } from)
        {
            _name.Text = from.Name;
            _prompt.Text = from.Prompt;
            _schedule.SelectedIndex = (int)from.Trigger;
            _time.Text = from.TimeOfDay?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "09:00";
            _day.SelectedItem = from.Day ?? DayOfWeek.Friday;
            _interval.Value = from.IntervalMinutes ?? 2;
            _maxMinutes.Value = from.MaxMinutes;
            _maxTokens.Value = from.MaxTokens / 1000;
            _catchUp.IsChecked = from.MissedRuns == MissedRunPolicy.CatchUpOnce;
            _inputFolder.Text = from.InputFolder;
            _inputPattern.Text = from.InputPattern ?? RoutineInputSpec.DefaultPattern;
            _onlyUnprocessed.IsChecked = from.OnlyUnprocessed;
        }
        else
        {
            _schedule.SelectedIndex = (int)RoutineTrigger.Daily;
        }
        _schedule.SelectionChanged += (_, _) => RefreshWhen();

        _pickFolder.Click += (_, _) => _ = PickFolderAsync();
        _inputSection.IsVisible = _isLearned;
        if (_isLearned)
        {
            // A learned run needs no prompt, model or token budget, so those fields are hidden.
            _promptLabel.IsVisible = _prompt.IsVisible = false;
            _maxTokens.IsVisible = false;
            _maxTokensLabel.IsVisible = false;
            _inputSection.Children.Add(Label("Folder to watch"));
            _inputSection.Children.Add(FolderRow());
            _inputSection.Children.Add(PatternRow());
            _inputSection.Children.Add(_onlyUnprocessed);
        }

        var save = new Button { Content = existing is null ? "Create routine" : "Save", IsDefault = true };
        save.Click += (_, _) => Accept();
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => Close(null);

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = Title, FontSize = 18, FontWeight = FontWeight.SemiBold },
                    Label("Buzzy"), _buzzy,
                    Label("Name"), _name,
                    _promptLabel, _prompt, _followWorkflow,
                    _inputSection,
                    Label("When"), _schedule, _whenRow,
                    Label("Limits for each run"),
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 8,
                        Children = { _maxMinutes, Muted("minutes at most"), _maxTokens, _maxTokensLabel },
                    },
                    _catchUp,
                    new Border
                    {
                        Background = new SolidColorBrush(Color.Parse("#252526")), CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(12), Margin = new Thickness(0, 6, 0, 0), Child = _toolsText,
                    },
                    _error,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 6, 0, 0), Children = { cancel, save },
                    },
                },
            },
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close(null);
        };

        RefreshWhen();
        RefreshTools();
    }

    /// <param name="draft">A new routine prefilled from elsewhere (Repeat every…), saved as new.</param>
    /// <param name="store">Passed so a learned Excel routine shows the watched-folder fields.</param>
    public static Task<Routine?> ShowAsync(Window owner, Routine? existing, IReadOnlyList<BuzzyProfile> buzzies,
        string? preselectBuzzyId, Routine? draft = null, BuzzyStore? store = null) =>
        new RoutineEditorWindow(existing, buzzies, preselectBuzzyId, draft, store).ShowDialog<Routine?>(owner);

    private Control FolderRow()
    {
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_pickFolder, Dock.Right);
        _pickFolder.Margin = new Thickness(8, 0, 0, 0);
        row.Children.Add(_pickFolder);
        row.Children.Add(_inputFolder);
        return row;
    }

    private Control PatternRow() => new StackPanel
    {
        Orientation = Orientation.Horizontal, Spacing = 8,
        Children = { Muted("Files matching"), _inputPattern, Muted("such as Sales *.xlsx") },
    };

    private async Task PickFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose the folder to watch for input files",
            AllowMultiple = false,
        });
        if (folders.Count == 0)
            return;

        var chosen = folders[0].TryGetLocalPath();
        if (chosen is null)
        {
            ShowError("That folder can't be reached from this computer.");
            return;
        }

        // Refused here exactly as a run would refuse it, so a bad folder is caught while editing.
        var buzzy = SelectedBuzzy();
        if (buzzy is null || _store is null)
        {
            ShowError("Create a Buzzy first.");
            return;
        }
        var resolution = WorkspacePathGuard.Resolve(_store.WorkspaceOf(buzzy.Id), buzzy.Folders, chosen, WorkspacePathGuard.Access.Read);
        if (!resolution.IsAllowed)
        {
            ShowError(resolution.Error!);
            return;
        }
        _error.IsVisible = false;
        _inputFolder.Text = resolution.FullPath;
    }

    private RoutineTrigger Trigger => (RoutineTrigger)Math.Max(0, _schedule.SelectedIndex);

    private void RefreshWhen()
    {
        _whenRow.Children.Clear();
        switch (Trigger)
        {
            case RoutineTrigger.Daily:
                _whenRow.Children.Add(Muted("at"));
                _whenRow.Children.Add(_time);
                break;
            case RoutineTrigger.Weekly:
                _whenRow.Children.Add(Muted("on"));
                _whenRow.Children.Add(_day);
                _whenRow.Children.Add(Muted("at"));
                _whenRow.Children.Add(_time);
                break;
            case RoutineTrigger.Interval:
                _whenRow.Children.Add(Muted("every"));
                _whenRow.Children.Add(_interval);
                _whenRow.Children.Add(Muted("minutes"));
                break;
        }
        _whenRow.Children.Add(Muted(Trigger == RoutineTrigger.Manual ? "" : TimeZoneInfo.Local.DisplayName));
    }

    private void RefreshTools()
    {
        var buzzy = SelectedBuzzy();
        if (buzzy is null)
        {
            _toolsText.Text = "Create a Buzzy first.";
            return;
        }

        if (_isLearned)
        {
            _toolsText.Text =
                $"{buzzy.Name}'s learned rules are applied to one file at a time with no AI model and no tools, " +
                "so nothing is sent anywhere and a run costs nothing. The report is saved in the workspace's reports folder; " +
                "the input file is never changed. A file this routine has already done is skipped. " +
                "Routines run only while Litos is open; closing the window keeps Litos running in the tray.";
            return;
        }

        var tools = buzzy.Tools.Concat(BuzzyToolPolicy.AlwaysGranted).Distinct()
            .Where(t => BuzzyToolPolicy.Grantable.Contains(t) && t != BuzzyToolNames.Shell).Order();
        _toolsText.Text =
            $"Runs as {buzzy.Name}, in its workspace, with its memory, using the model chosen with /model. " +
            $"It can use: {string.Join(", ", tools)}. Scheduled runs never use the shell and never wait for approval. " +
            "Routines run only while Litos is open; closing the window keeps Litos running in the tray.";
    }

    private BuzzyProfile? SelectedBuzzy() =>
        _buzzy.SelectedIndex >= 0 && _buzzy.SelectedIndex < _buzzies.Count ? _buzzies[_buzzy.SelectedIndex] : null;

    private void Accept()
    {
        var buzzy = SelectedBuzzy();
        var name = _name.Text?.Trim() ?? "";
        var prompt = _prompt.Text?.Trim() ?? "";
        TimeOnly? time = null;
        if (Trigger is RoutineTrigger.Daily or RoutineTrigger.Weekly)
        {
            if (!TimeOnly.TryParseExact(_time.Text?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                ShowError("Enter the time as HH:mm, for example 09:00 or 17:30.");
                return;
            }
            time = parsed;
        }

        if (buzzy is null)
        {
            ShowError("Create a Buzzy first.");
            return;
        }
        if (name.Length == 0 || (prompt.Length == 0 && !_isLearned))
        {
            ShowError("Give the routine a name and say what it should do.");
            return;
        }

        // A learned workflow watches a folder instead: the folder must resolve for this Buzzy right
        // now, so a routine never saves pointing somewhere a run would refuse.
        string? folder = null;
        if (_isLearned)
        {
            var typed = _inputFolder.Text?.Trim() ?? "";
            if (typed.Length == 0)
            {
                ShowError("Choose the folder this routine should watch for input files.");
                return;
            }
            if (_store is null)
            {
                ShowError("The folder can't be checked in this window.");
                return;
            }
            var resolution = WorkspacePathGuard.Resolve(_store.WorkspaceOf(buzzy.Id), buzzy.Folders, typed, WorkspacePathGuard.Access.Read);
            if (!resolution.IsAllowed)
            {
                ShowError(resolution.Error!);
                return;
            }
            folder = resolution.FullPath;
        }

        var routine = new Routine(
            Id: _existing?.Id ?? Guid.NewGuid().ToString("n"),
            BuzzyId: buzzy.Id,
            Name: name,
            Prompt: prompt,
            Trigger: Trigger,
            TimeOfDay: time,
            Day: Trigger == RoutineTrigger.Weekly ? (DayOfWeek?)_day.SelectedItem : null,
            IntervalMinutes: Trigger == RoutineTrigger.Interval ? (int)(_interval.Value ?? 2) : null,
            TimeZoneId: _existing?.TimeZoneId ?? TimeZoneInfo.Local.Id,
            Enabled: _existing?.Enabled ?? true,
            MaxMinutes: (int)(_maxMinutes.Value ?? Routine.DefaultMaxMinutes),
            MaxTokens: (int)(_maxTokens.Value ?? Routine.DefaultMaxTokens / 1000) * 1000,
            MissedRuns: _catchUp.IsChecked == true ? MissedRunPolicy.CatchUpOnce : MissedRunPolicy.Skip,
            // A changed schedule starts afresh from now, so an edit never makes past times look due.
            CreatedAt: _existing is { } old && old.Trigger == Trigger && old.IntervalMinutes == (Trigger == RoutineTrigger.Interval ? (int?)(int)(_interval.Value ?? 2) : null)
                ? old.CreatedAt
                : DateTimeOffset.UtcNow,
            LastScheduledAt: _existing is null ? null : DateTimeOffset.UtcNow,
            SkillName: _followWorkflow.IsChecked == true ? _source?.SkillName : null,
            SkillVersion: _followWorkflow.IsChecked == true ? _source?.SkillVersion : null,
            InputFolder: folder,
            InputPattern: _isLearned ? _inputPattern.Text?.Trim() ?? RoutineInputSpec.DefaultPattern : null,
            OnlyUnprocessed: _onlyUnprocessed.IsChecked != false);
        Close(routine);
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
    }

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 12, Foreground = Dim, Margin = new Thickness(0, 6, 0, 0) };

    private static TextBlock Muted(string text) => new() { Text = text, Foreground = Dim, VerticalAlignment = VerticalAlignment.Center };
}
