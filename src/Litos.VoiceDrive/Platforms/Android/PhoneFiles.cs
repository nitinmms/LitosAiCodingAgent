using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Provider;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Drive;

namespace Litos.VoiceDrive;

public enum ReceivedFileStatus { Downloading, Saved, Failed }

/// <summary>One file Litos sent, as the Files screen lists it. Kept in files.json in the app's data folder.</summary>
public sealed record ReceivedFile
{
    public required string FileId { get; init; }
    public required string Name { get; init; }
    public long Size { get; init; }
    public string? ContentType { get; init; }
    public required string Url { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
    public ReceivedFileStatus Status { get; init; }

    /// <summary>The app's own copy, which Open and Share use.</summary>
    public string? LocalPath { get; init; }

    /// <summary>The copy in Download/Litos (a MediaStore content URI), for the phone's Files app.</summary>
    public string? DownloadsUri { get; init; }

    public string? Problem { get; init; }
}

/// <summary>
/// Files from Litos (docs/ReadMe_VoiceDrive.md §13.5): downloads each one from its pre-signed link, keeps a copy in
/// the app (for the Files screen's Open/Share) and one in Download/Litos (no storage permission needed on Android
/// 10+), posts a notification that opens it, and has the drive say "I've saved … to your phone". A download that
/// fails is retried until its link expires, also after the app restarts.
/// </summary>
public sealed class PhoneFiles
{
    const string ChannelId = "files";
    static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    readonly object _gate = new();
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    readonly HashSet<string> _inFlight = new();
    List<ReceivedFile> _files = new();
    Context _ctx = null!;
    Action<string> _log = _ => { };

    /// <summary>Where the "saved" line is spoken; the running drive sets it, null between drives.</summary>
    public Action<string>? Announce { get; set; }

    public event Action? Changed;

    string IndexPath => Path.Combine(FileSystem.AppDataDirectory, "files.json");
    static string LocalFolder => Path.Combine(FileSystem.AppDataDirectory, "received");

    public IReadOnlyList<ReceivedFile> Files
    {
        get { lock (_gate) return _files.OrderByDescending(f => f.ReceivedAt).ToArray(); }
    }

    public void Init(Context ctx, Action<string> log)
    {
        _ctx = ctx;
        _log = log;
        try
        {
            if (File.Exists(IndexPath))
                _files = JsonSerializer.Deserialize<List<ReceivedFile>>(File.ReadAllText(IndexPath)) ?? new();
        }
        catch (Exception ex)
        {
            _log($"Files list unreadable, starting empty: {ex.Message}");
        }
        foreach (var pending in Files.Where(f => f.Status == ReceivedFileStatus.Downloading))
            Start(pending.FileId);
    }

    /// <summary>A <c>file</c> reply from the PC. A file already known (a resent message) is ignored.</summary>
    public void Offer(VoiceFile file)
    {
        lock (_gate)
        {
            if (_files.Any(f => f.FileId == file.FileId)) return;
            _files.Add(new ReceivedFile
            {
                FileId = file.FileId,
                Name = SafeName(file.Name),
                Size = file.Size,
                ContentType = file.ContentType,
                Url = file.Url,
                ExpiresAt = file.ExpiresAt,
                ReceivedAt = DateTimeOffset.Now,
                Status = ReceivedFileStatus.Downloading,
            });
            SaveIndex();
        }
        Changed?.Invoke();
        Start(file.FileId);
    }

    /// <summary>
    /// A file Litos made on the phone (§4.6): listed on the Files screen, copied to Download/Litos, with a notification.
    /// Litos tells the driver itself, so nothing is announced here. The answer, for the model, says where it went.
    /// </summary>
    public string AddMade(string path, string name)
    {
        var file = new ReceivedFile
        {
            FileId = "made-" + Guid.NewGuid().ToString("N")[..12],
            Name = SafeName(name),
            Size = new FileInfo(path).Length,
            ContentType = ContentTypeOf(name),
            Url = "",
            ExpiresAt = DateTimeOffset.MaxValue,
            ReceivedAt = DateTimeOffset.Now,
            Status = ReceivedFileStatus.Saved,
            LocalPath = path,
        };
        var downloads = CopyToDownloads(file, path);
        file = file with { DownloadsUri = downloads };
        lock (_gate)
        {
            _files.Add(file);
            SaveIndex();
        }
        _log($"Litos made {file.Name} ({file.Size:N0} bytes).");
        Notify(file, made: true);
        Changed?.Invoke();
        return downloads is null
            ? "It is on the app's Files screen (it couldn't be copied to Downloads), with a notification to open it."
            : "It is in the phone's Downloads/Litos folder and on the app's Files screen, with a notification to open it.";
    }

    static string ContentTypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".csv" => "text/csv",
        ".md" => "text/markdown",
        ".txt" => "text/plain",
        _ => "application/octet-stream",
    };

    public void Delete(string fileId)
    {
        ReceivedFile? file;
        lock (_gate)
        {
            file = _files.FirstOrDefault(f => f.FileId == fileId);
            if (file is null) return;
            _files.Remove(file);
            SaveIndex();
        }
        try
        {
            if (file.LocalPath is { } local && File.Exists(local)) File.Delete(local);
            if (file.DownloadsUri is { } uri) _ctx.ContentResolver!.Delete(Android.Net.Uri.Parse(uri)!, null, null);
        }
        catch (Exception ex)
        {
            _log($"Deleting {file.Name}: {ex.Message}");
        }
        Changed?.Invoke();
    }

    /// <summary>Opens the file in whatever app handles its type.</summary>
    public async Task OpenAsync(ReceivedFile file)
    {
        if (file.LocalPath is not { } path) return;
        await Launcher.Default.OpenAsync(new OpenFileRequest(file.Name, new ReadOnlyFile(path, file.ContentType ?? "application/octet-stream")));
    }

    public async Task ShareAsync(ReceivedFile file)
    {
        if (file.LocalPath is not { } path) return;
        await Share.Default.RequestAsync(new ShareFileRequest(file.Name, new ShareFile(path, file.ContentType ?? "application/octet-stream")));
    }

    void Start(string fileId)
    {
        lock (_gate)
            if (!_inFlight.Add(fileId)) return;
        _ = Task.Run(() => DownloadAsync(fileId));
    }

    async Task DownloadAsync(string fileId)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var file = Find(fileId);
                if (file is null) return; // deleted meanwhile
                if (DateTimeOffset.UtcNow > file.ExpiresAt)
                {
                    Update(fileId, f => f with { Status = ReceivedFileStatus.Failed, Problem = "The link expired before it could be downloaded." });
                    _log($"File {file.Name}: link expired.");
                    return;
                }
                try
                {
                    var local = await FetchAsync(file);
                    var downloads = CopyToDownloads(file, local);
                    Update(fileId, f => f with { Status = ReceivedFileStatus.Saved, LocalPath = local, DownloadsUri = downloads, Problem = null });
                    _log($"File {file.Name} saved ({new FileInfo(local).Length:N0} bytes).");
                    Notify(Find(fileId)!);
                    Announce?.Invoke(SpokenLines.FileSaved(file.Name));
                    return;
                }
                catch (Exception ex)
                {
                    var delay = RetryDelays[Math.Min(attempt, RetryDelays.Length - 1)];
                    _log($"File {file.Name}: download failed ({ex.GetType().Name}: {ex.Message}); retrying in {delay.TotalSeconds:0} s.");
                    Update(fileId, f => f with { Problem = ex.Message });
                    await Task.Delay(delay);
                }
            }
        }
        finally
        {
            lock (_gate) _inFlight.Remove(fileId);
        }
    }

    async Task<string> FetchAsync(ReceivedFile file)
    {
        var folder = Path.Combine(LocalFolder, file.FileId);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, file.Name);
        var partial = path + ".part";
        using (var response = await _http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync();
            await using var target = File.Create(partial);
            await source.CopyToAsync(target);
        }
        File.Move(partial, path, overwrite: true);
        return path;
    }

    /// <summary>A copy in Download/Litos, visible in the phone's Files app. Null if that fails; the app copy is enough.</summary>
    string? CopyToDownloads(ReceivedFile file, string localPath)
    {
        try
        {
            var values = new ContentValues();
            values.Put(MediaStore.IMediaColumns.DisplayName, file.Name);
            values.Put(MediaStore.IMediaColumns.MimeType, file.ContentType ?? "application/octet-stream");
            values.Put(MediaStore.IMediaColumns.RelativePath, Android.OS.Environment.DirectoryDownloads + "/Litos");
            values.Put(MediaStore.IMediaColumns.IsPending, 1);
            var resolver = _ctx.ContentResolver!;
            var uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri!, values)!;
            using (var output = resolver.OpenOutputStream(uri)!)
            using (var input = File.OpenRead(localPath))
                input.CopyTo(output);
            var done = new ContentValues();
            done.Put(MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(uri, done, null, null);
            return uri.ToString();
        }
        catch (Exception ex)
        {
            _log($"File {file.Name}: copy to Downloads failed ({ex.Message}); kept in the app.");
            return null;
        }
    }

    void Notify(ReceivedFile file, bool made = false)
    {
        try
        {
            var notifications = (NotificationManager)_ctx.GetSystemService(Context.NotificationService)!;
            notifications.CreateNotificationChannel(new NotificationChannel(ChannelId, "Files from Litos", NotificationImportance.Default));
            var open = new Intent(_ctx, typeof(MainActivity)).SetAction(MainActivity.OpenFilesAction).AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
            var pending = PendingIntent.GetActivity(_ctx, file.FileId.GetHashCode(), open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            var notification = new Notification.Builder(_ctx, ChannelId)
                .SetContentTitle(made ? "Litos made a file" : "Litos sent you a file")!
                .SetContentText($"{file.Name} is in Download/Litos and in the app's Files.")!
                .SetSmallIcon(_ctx.ApplicationInfo!.Icon)!
                .SetContentIntent(pending)!
                .SetAutoCancel(true)!
                .Build()!;
            notifications.Notify(1000 + (file.FileId.GetHashCode() & 0xFFFF), notification);
        }
        catch (Exception ex)
        {
            _log($"Notification for {file.Name} failed: {ex.Message}");
        }
    }

    ReceivedFile? Find(string fileId)
    {
        lock (_gate) return _files.FirstOrDefault(f => f.FileId == fileId);
    }

    void Update(string fileId, Func<ReceivedFile, ReceivedFile> change)
    {
        lock (_gate)
        {
            var i = _files.FindIndex(f => f.FileId == fileId);
            if (i < 0) return;
            _files[i] = change(_files[i]);
            SaveIndex();
        }
        Changed?.Invoke();
    }

    void SaveIndex()
    {
        Directory.CreateDirectory(FileSystem.AppDataDirectory);
        File.WriteAllText(IndexPath, JsonSerializer.Serialize(_files));
    }

    /// <summary>Just the file name, with nothing that could climb out of the folder.</summary>
    static string SafeName(string name)
    {
        var safe = Path.GetFileName(name.Replace('\\', '/'));
        foreach (var c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
        return string.IsNullOrWhiteSpace(safe) || safe is "." or ".." ? "file" : safe;
    }
}
