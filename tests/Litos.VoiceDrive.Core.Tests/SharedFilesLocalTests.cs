using System.Text;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Tasks;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>Files shared from the phone and read on the phone itself (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.5): no PC.</summary>
public sealed class SharedFilesLocalTests : IDisposable
{
    readonly string _folder = Path.Combine(Path.GetTempPath(), "litos-shared-local-tests", Guid.NewGuid().ToString("N"));
    readonly List<string> _read = [];

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    SharedFiles Open(Func<string, string, bool, CancellationToken, Task<LocalRead>> read, TimeProvider? clock = null) =>
        new(_folder, new HttpClient(), (_, _, _) => throw new InvalidOperationException("nothing goes to the PC"), _ => Task.CompletedTask, _ => { }, clock)
        {
            ReadLocally = read,
            RetryDelays = [TimeSpan.FromMilliseconds(30)],
        };

    async Task<LocalRead> Reader(string path, string name, bool isLink, CancellationToken ct)
    {
        lock (_read) _read.Add(name);
        var readable = path + ".md";
        await File.WriteAllTextAsync(readable, "The text of " + name, ct);
        return new LocalRead(isLink ? "The page's title" : name, "Notes on " + name, "The text of " + name, readable);
    }

    [Fact]
    public async Task AFileIsReadOnThePhoneAndKept()
    {
        var files = Open(Reader);
        files.Load();
        await files.AddAsync("lease.pdf", new MemoryStream(Encoding.UTF8.GetBytes("%PDF")));
        await Wait.Until(() => files.Files.Single().Status == SharedFileStatus.Ready, "ready");
        var file = files.Files.Single();
        Assert.Equal("Notes on lease.pdf", file.Summary);
        Assert.True(File.Exists(file.LocalPath)); // kept on the phone, not deleted after reading
        Assert.True(File.Exists(file.ReadablePath));
        Assert.Null(file.PcPath);
        var note = files.ConversationNote()!;
        Assert.Contains("lease.pdf", note);
        Assert.DoesNotContain("PC", note);
    }

    [Fact]
    public async Task ALinkTakesThePagesTitle()
    {
        var files = Open(Reader);
        files.Load();
        await files.AddTextAsync("Look at https://example.com/story");
        await Wait.Until(() => files.Files.Single().Status == SharedFileStatus.Ready, "ready");
        Assert.Equal("The page's title", files.Files.Single().Name);
    }

    [Fact]
    public async Task AProblemFailsTheFileWithItsReason()
    {
        var files = Open((_, _, _, _) => throw new ShareProblem("There's no text in it."));
        files.Load();
        await files.AddAsync("scan.pdf", new MemoryStream([1, 2, 3]));
        await Wait.Until(() => files.Files.Single().Status == SharedFileStatus.Failed, "failed");
        Assert.Equal("There's no text in it.", files.Files.Single().Problem);
    }

    [Fact]
    public async Task NoSignalIsTriedAgain()
    {
        var tries = 0;
        var files = Open((path, name, link, ct) => ++tries < 3 ? throw new HttpRequestException("no signal") : Reader(path, name, link, ct));
        files.Load();
        await files.AddAsync("notes.txt", new MemoryStream("hello"u8.ToArray()));
        await Wait.Until(() => files.Files.Single().Status == SharedFileStatus.Ready, "ready after retries");
        Assert.Equal(3, tries);
    }

    [Fact]
    public async Task FilesAreDeletedAfterThirtyDays()
    {
        var files = Open(Reader);
        files.Load();
        await files.AddAsync("old.txt", new MemoryStream("x"u8.ToArray()));
        await Wait.Until(() => files.Files.Single().Status == SharedFileStatus.Ready, "ready");
        var folder = Path.GetDirectoryName(files.Files.Single().LocalPath)!;

        var later = Open(Reader, new StoppedClock(DateTimeOffset.UtcNow + SharedFiles.KeptFor + TimeSpan.FromDays(1)));
        later.Load();
        Assert.Empty(later.Files);
        Assert.False(Directory.Exists(folder));
    }
}

public class PhoneListsSnapshotTests : IDisposable
{
    readonly string _folder = Path.Combine(Path.GetTempPath(), "litos-lists-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ASnapshotRestoresTheListsAndReminders()
    {
        var clock = new StoppedClock(new DateTimeOffset(2026, 12, 28, 14, 0, 0, TimeSpan.FromHours(5.5)));
        var lists = new PhoneLists(Path.Combine(_folder, "a.json"), clock);
        lists.Add("shopping", "milk");
        lists.Remind("", "call the CA", ReminderTime.Resolve(new ReminderRequest(InMinutes: 30), lists.Now, lists.Zone).Reminder!);
        var snapshot = lists.Snapshot();

        var other = new PhoneLists(Path.Combine(_folder, "b.json"), clock);
        other.Add("work", "to be replaced");
        var changed = 0;
        other.Changed += () => changed++;
        other.Restore(snapshot);
        Assert.Equal(1, changed);
        Assert.Equal("milk", Assert.Single(other.Open("shopping")).Item.Text);
        Assert.Empty(other.Open("work"));
        Assert.Single(other.WithReminders());
        var added = other.Add("shopping", "bread"); // ids carry on, never reused
        Assert.True(added.Id > 2);
        Assert.Equal(2, new PhoneLists(Path.Combine(_folder, "b.json"), clock).Open("shopping").Count); // saved
    }
}
