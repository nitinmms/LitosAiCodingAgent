using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Litos.Office.Exec;

namespace Litos.Gui.Buzzies;

/// <summary>
/// What a learned skill's run checked and what it produced (design §3 wizard page 4, and "Run
/// again"): a pass/warn/fail line per check, the summary, and Open output when a report was
/// published. A failed run says so in red and never looks like a success.
/// </summary>
public static class LearnedReportView
{
    private static readonly IBrush Dim = new SolidColorBrush(Color.Parse("#9A9A9A"));
    private static readonly IBrush Pass = new SolidColorBrush(Color.Parse("#89D185"));
    private static readonly IBrush Warn = new SolidColorBrush(Color.Parse("#D7BA7D"));
    private static readonly IBrush Fail = new SolidColorBrush(Color.Parse("#F48771"));

    /// <param name="failedHeading">The red heading for a failed run ("Not learned yet" in the
    /// wizard, "The report wasn't written" for a later run).</param>
    public static Control Build(RunResult result, string failedHeading, Action<string>? openOutput)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = result.Succeeded ? "Every check passed" : failedHeading,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = result.Succeeded ? Pass : Fail,
        });
        panel.Children.Add(new TextBlock { Text = result.Summary, TextWrapping = TextWrapping.Wrap });

        foreach (var item in result.Report.Items)
            panel.Children.Add(Line(item.Level, item.Detail is null ? item.Message : $"{item.Message} {item.Detail}"));
        foreach (var finding in result.Findings)
            panel.Children.Add(Line(finding.Severity == Litos.Office.FindingSeverity.Error ? ValidationLevel.Fail : ValidationLevel.Warn, finding.Message));

        if (result.OutputPath is { } path && openOutput is not null)
        {
            var open = new Button { Content = "Open output", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
            ToolTip.SetTip(open, path);
            open.Click += (_, _) => openOutput(path);
            panel.Children.Add(open);
            panel.Children.Add(new TextBlock { Text = path, Foreground = Dim, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        }
        return panel;
    }

    private static Control Line(ValidationLevel level, string text) => new StackPanel
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6,
        Children =
        {
            new TextBlock
            {
                Text = level switch { ValidationLevel.Pass => "✓", ValidationLevel.Warn => "!", _ => "✗" },
                Width = 14,
                FontWeight = FontWeight.Bold,
                Foreground = level switch { ValidationLevel.Pass => Pass, ValidationLevel.Warn => Warn, _ => Fail },
            },
            new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 640 },
        },
    };

    /// <summary>A small window for a run outside the wizard ("Run again").</summary>
    public static Task ShowAsync(Window owner, string title, RunResult result, Action<string> openOutput)
    {
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        var window = new Window
        {
            Title = title,
            Width = 640,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#1E1E1E")),
        };
        close.Click += (_, _) => window.Close();
        window.Content = new ScrollViewer
        {
            // Margin on the child, not Padding on the ScrollViewer (CLAUDE.md, Avalonia).
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 10,
                Children = { Build(result, "The report wasn't written", openOutput), close },
            },
        };
        return window.ShowDialog(owner);
    }
}
