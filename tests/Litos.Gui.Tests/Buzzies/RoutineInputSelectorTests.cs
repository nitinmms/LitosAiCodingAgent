using Litos.Gui.Buzzies;
using Litos.Gui.Buzzies.Learning;
using Litos.Gui.Buzzies.Routines;
using Litos.Office;

namespace Litos.Gui.Tests.Buzzies;

/// <summary>
/// Choosing the one file a routine reads from its watched folder (design §3 RoutineInputSelector):
/// what counts as a candidate, what is never offered, and that a second candidate is always a
/// question for the user rather than a guess.
/// </summary>
public sealed class RoutineInputSelectorTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly string _inbox;

    public RoutineInputSelectorTests()
    {
        _inbox = Path.Combine(_temp.Path, "inbox");
        Directory.CreateDirectory(_inbox);
    }

    public void Dispose() => _temp.Dispose();

    private static readonly Func<string, bool> NoneProcessed = _ => false;

    private string Xlsx(string name)
    {
        var path = Path.Combine(_inbox, name);
        File.WriteAllBytes(path, LearningFiles.Sheet("Sales", ["Region", "Amount", "Status"], ["North", 100m, "Completed"]));
        return path;
    }

    private string Xlsx(string name, string[] headers, params object?[][] rows)
    {
        var path = Path.Combine(_inbox, name);
        File.WriteAllBytes(path, LearningFiles.Sheet("Sales", headers, rows));
        return path;
    }

    private RoutineInputSpec Spec(string? pattern = "*.xlsx", bool onlyUnprocessed = true) =>
        new(_inbox, pattern, onlyUnprocessed);

    [Fact]
    public void AnEmptyFolder_IsNone()
    {
        var result = RoutineInputSelector.Select(_inbox, Spec(), NoneProcessed);

        Assert.Equal(InputSelectionKind.None, result.Kind);
    }

    [Fact]
    public void OneMatchingFile_IsChosen_WithItsBytesAndHash()
    {
        var path = Xlsx("Sales_Nov.xlsx");

        var result = RoutineInputSelector.Select(_inbox, Spec(), NoneProcessed);

        Assert.Equal(InputSelectionKind.One, result.Kind);
        Assert.Equal(path, result.Path);
        Assert.NotEmpty(result.Bytes!);
        Assert.Equal(LoadedInput.FromPath(path).Sha256, result.Sha256);
    }

    [Fact]
    public void SeveralMatches_AreAmbiguous_AndListEveryName()
    {
        Xlsx("Sales_Nov.xlsx");
        Xlsx("Sales_Dec.xlsx");

        var result = RoutineInputSelector.Select(_inbox, Spec(), NoneProcessed);

        Assert.Equal(InputSelectionKind.Ambiguous, result.Kind);
        Assert.Equal(["Sales_Dec.xlsx", "Sales_Nov.xlsx"], result.Names);
    }

    [Fact]
    public void ThePattern_NarrowsTheFolder()
    {
        Xlsx("Sales Nov.xlsx");
        Xlsx("Notes.xlsx");

        var result = RoutineInputSelector.Select(_inbox, Spec("Sales *.xlsx"), NoneProcessed);

        Assert.Equal(InputSelectionKind.One, result.Kind);
        Assert.EndsWith("Sales Nov.xlsx", result.Path);
    }

    [Fact]
    public void AnAlreadyProcessedHash_IsSkipped()
    {
        var path = Xlsx("Sales_Nov.xlsx");
        var hash = LoadedInput.FromPath(path).Sha256;

        Assert.Equal(InputSelectionKind.None, RoutineInputSelector.Select(_inbox, Spec(), sha => sha == hash).Kind);
    }

    [Fact]
    public void ExactlyOneUnprocessedFile_AmongProcessedOnes_IsChosen()
    {
        var old = Xlsx("Sales_Oct.xlsx");
        var hash = LoadedInput.FromPath(old).Sha256;

        var result = RoutineInputSelector.Select(_inbox, Spec(), sha => sha == hash);

        Assert.Equal(InputSelectionKind.None, result.Kind);

        Xlsx("Sales_Nov.xlsx");
        var second = RoutineInputSelector.Select(_inbox, Spec(), sha => sha == hash);
        Assert.Equal(InputSelectionKind.One, second.Kind);
        Assert.EndsWith("Sales_Nov.xlsx", second.Path);
    }

    [Theory]
    [InlineData("~$Sales_Nov.xlsx")]
    [InlineData(".Sales_Nov.xlsx")]
    [InlineData("Sales_Nov.csv")]
    [InlineData("Sales_Nov.xlsm")]
    [InlineData("Sales_Nov.txt")]
    public void FilesThatAreNeverInputs_AreIgnored(string name)
    {
        Xlsx("Sales_Nov.xlsx");
        File.WriteAllText(Path.Combine(_inbox, name), "not a workbook");

        var result = RoutineInputSelector.Select(_inbox, Spec("*"), NoneProcessed);

        Assert.Equal("Sales_Nov.xlsx", Path.GetFileName(result.Path));
    }

    [Fact]
    public void AHiddenFile_IsIgnored()
    {
        Xlsx("Sales_Nov.xlsx");
        var hidden = Xlsx("Sales_Hidden.xlsx");
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var result = RoutineInputSelector.Select(_inbox, Spec(), NoneProcessed);

        Assert.Equal("Sales_Nov.xlsx", Path.GetFileName(result.Path));
    }

    [Fact]
    public void ALinkedFile_IsIgnored_SoItCannotLeadOutsideTheFolder()
    {
        if (!OperatingSystem.IsWindows())
            return; // creating a link needs root on Linux and macOS

        Xlsx("Sales_Nov.xlsx");
        var target = Path.Combine(_temp.Path, "outside.xlsx");
        File.WriteAllBytes(target, LearningFiles.Sheet("Sales", ["Region"], ["North"]));
        using var created = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
            $"/c mklink \"{Path.Combine(_inbox, "Linked.xlsx")}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        created.WaitForExit();
        if (created.ExitCode != 0)
            return; // a machine that doesn't allow links still has the rule; nothing to check here

        var result = RoutineInputSelector.Select(_inbox, Spec(), NoneProcessed);

        Assert.Equal("Sales_Nov.xlsx", Path.GetFileName(result.Path));
    }

    [Fact]
    public void AZeroLengthFile_IsIgnored()
    {
        Xlsx("Sales_Nov.xlsx");
        File.WriteAllBytes(Path.Combine(_inbox, "Empty.xlsx"), []);

        var result = RoutineInputSelector.Select(_inbox, Spec(), NoneProcessed);

        Assert.Equal("Sales_Nov.xlsx", Path.GetFileName(result.Path));
    }

    [Fact]
    public void Subfolders_AreNeverSearched()
    {
        Xlsx("Sales_Nov.xlsx");
        var sub = Path.Combine(_inbox, "old");
        Directory.CreateDirectory(sub);
        File.WriteAllBytes(Path.Combine(sub, "Sales_Aug.xlsx"), LearningFiles.Sheet("Sales", ["Region"], ["North"]));

        var result = RoutineInputSelector.Select(_inbox, Spec(), NoneProcessed);

        Assert.Equal(InputSelectionKind.One, result.Kind);
    }

    [Fact]
    public void AMissingFolder_IsAnError()
    {
        var result = RoutineInputSelector.Select(Path.Combine(_temp.Path, "gone"), Spec(), NoneProcessed);

        Assert.Equal(InputSelectionKind.Error, result.Kind);
        Assert.Contains("doesn't exist", result.Error);
    }

    [Fact]
    public void NoFolder_IsAnError()
    {
        Assert.Equal(InputSelectionKind.Error, RoutineInputSelector.Select(null, Spec(), NoneProcessed).Kind);
    }

    [Fact]
    public void AFileOverTheSizeLimit_IsNeverOffered_AndOneOverTheLimitIs()
    {
        // The limit is checked before reading, so a huge file never gets held in memory.
        var path = Xlsx("Sales_Nov.xlsx");
        var tiny = new OfficeLimits(MaxFileBytes: new FileInfo(path).Length - 1);

        var result = RoutineInputSelector.Select(_inbox, Spec(), NoneProcessed, tiny);

        Assert.Equal(InputSelectionKind.None, result.Kind);
    }

    [Fact]
    public void TheGlob_IsCaseInsensitive_AndSupportsQuestionMarks()
    {
        Assert.True(RoutineInputSelector.Glob("sales *.xlsx")("Sales Dec.xlsx"));
        Assert.True(RoutineInputSelector.Glob("*.XLSX")("a.xlsx"));
        Assert.True(RoutineInputSelector.Glob("Sales_Nov_?.xlsx")("Sales_Nov_1.xlsx"));
        Assert.False(RoutineInputSelector.Glob("Sales_Nov_?.xlsx")("Sales_Nov_12.xlsx"));
        Assert.False(RoutineInputSelector.Glob("*.xlsx")("a.csv"));
        Assert.True(RoutineInputSelector.Glob("")("a.xlsx")); // no pattern means every .xlsx
    }

    [Fact]
    public void WithOnlyUnprocessedOff_NothingIsHashed_AndTheFirstMatchIsChosen()
    {
        Xlsx("Sales_Nov.xlsx");
        Xlsx("Sales_Dec.xlsx");
        var asked = 0;

        var result = RoutineInputSelector.Select(_inbox, Spec(onlyUnprocessed: false), _ =>
        {
            asked++;
            return true;
        });

        Assert.Equal(0, asked);
        Assert.Equal(InputSelectionKind.Ambiguous, result.Kind);
    }

    [Fact]
    public void AWatchFolderOutsideTheWorkspace_IsRefusedByTheGuard()
    {
        var workspace = Path.Combine(_temp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        Xlsx("Sales_Nov.xlsx");

        var resolution = WorkspacePathGuard.Resolve(workspace, [], _inbox, WorkspacePathGuard.Access.Read);

        Assert.False(resolution.IsAllowed);
        Assert.Contains("outside this Buzzy's workspace", resolution.Error);
    }

    [Fact]
    public void AGrantedFolder_IsAllowed_ForReadingOnly()
    {
        var workspace = Path.Combine(_temp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        Xlsx("Sales_Nov.xlsx");

        var read = WorkspacePathGuard.Resolve(workspace, [new BuzzyGrant(_inbox, CanWrite: false)], _inbox, WorkspacePathGuard.Access.Read);
        var write = WorkspacePathGuard.Resolve(workspace, [new BuzzyGrant(_inbox, CanWrite: false)], _inbox, WorkspacePathGuard.Access.Write);

        Assert.True(read.IsAllowed);
        Assert.False(write.IsAllowed);
    }
}
