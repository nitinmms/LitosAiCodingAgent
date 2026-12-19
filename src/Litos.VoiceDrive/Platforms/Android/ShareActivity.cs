using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Webkit;
using Android.Widget;

namespace Litos.VoiceDrive;

/// <summary>
/// "Share → Litos Voice Drive" in any app (docs/ReadMe_VoiceDrive.md §13.9): files, photos, text and web links. Copies what was shared while this activity
/// is open, because the right to read it ends with it, then opens the app's Files screen. Separate from
/// <see cref="MainActivity"/>, so sharing never starts a second copy of the app inside the sharing app's task, and is
/// never taken for the car's voice button.
/// </summary>
[Activity(Label = "Litos Voice Drive", Theme = "@android:style/Theme.Translucent.NoTitleBar", Exported = true, ExcludeFromRecents = true, NoHistory = false)]
[IntentFilter([Intent.ActionSend, Intent.ActionSendMultiple], Categories = [Intent.CategoryDefault], DataMimeTypes =
[
    "image/*", "text/*", "application/pdf", "application/json", "application/xml", "application/octet-stream",
    "application/msword", "application/vnd.ms-excel", "application/vnd.ms-powerpoint",
    "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
    "application/vnd.openxmlformats-officedocument.presentationml.presentation",
])]
public sealed class ShareActivity : Activity
{
    const int MaxAtOnce = 10;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState is not null) // recreated (e.g. turned): the first one has taken the files
        {
            Finish();
            return;
        }
        _ = TakeAsync(Intent);
    }

    async Task TakeAsync(Intent? intent)
    {
        var host = DriveHost.Instance;
        try
        {
            await host.InitAsync(this);
            var uris = Uris(intent);
            if (uris.Count > MaxAtOnce)
            {
                Toast.MakeText(this, $"Taking the first {MaxAtOnce} of {uris.Count} files.", ToastLength.Long)!.Show();
                uris = uris.Take(MaxAtOnce).ToList();
            }
            foreach (var uri in uris) await Task.Run(() => ShareIntake.AddAsync(this, uri));
            if (uris.Count == 0 && intent?.GetStringExtra(Intent.ExtraText) is { Length: > 0 } text) // a piece of text or a link
                await host.Shared.AddTextAsync(text);
        }
        catch (Exception ex)
        {
            host.Log.Write($"Taking what was shared failed: {ex.GetType().Name}: {ex.Message}");
            Toast.MakeText(this, "Voice Drive couldn't read that.", ToastLength.Long)!.Show();
        }
        StartActivity(new Intent(this, typeof(MainActivity)).SetAction(MainActivity.OpenFilesAction).AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop));
        Finish();
    }

    /// <summary>The shared files. Only other apps' content links: a file path, or a link into this app's own files, is a trick.</summary>
    List<Android.Net.Uri> Uris(Intent? intent)
    {
        var found = new List<Android.Net.Uri>();
        if (intent?.ClipData is { } clip)
            for (var i = 0; i < clip.ItemCount; i++)
                if (clip.GetItemAt(i)?.Uri is { } uri) found.Add(uri);
#pragma warning disable CA1422 // the typed overloads are Android 13+
        if (found.Count == 0 && intent?.Action == Intent.ActionSend && intent.GetParcelableExtra(Intent.ExtraStream) is Android.Net.Uri one)
            found.Add(one);
        if (found.Count == 0 && intent?.Action == Intent.ActionSendMultiple)
            foreach (var item in intent.GetParcelableArrayListExtra(Intent.ExtraStream) ?? new List<Java.Lang.Object>())
                if (item is Android.Net.Uri uri) found.Add(uri);
#pragma warning restore CA1422
        return found.Where(u => u.Scheme == ContentResolver.SchemeContent
            && u.Authority?.StartsWith(PackageName!, StringComparison.OrdinalIgnoreCase) != true).ToList();
    }
}

/// <summary>Files on their way into <see cref="DriveHost.Shared"/>: named properly, and photos made a sensible size.</summary>
static class ShareIntake
{
    /// <summary>The longer side of a photo sent to Litos: enough to read a page of text, a fraction of a camera photo's size.</summary>
    const int MaxPhotoSide = 2048;

    public static async Task AddAsync(Context ctx, Android.Net.Uri uri)
    {
        var resolver = ctx.ContentResolver!;
        var type = resolver.GetType(uri);
        string? name = null;
        using (var cursor = resolver.Query(uri, [IOpenableColumns.DisplayName], null, null, null))
            if (cursor is not null && cursor.MoveToFirst()) name = cursor.GetString(0);
        await using var stream = resolver.OpenInputStream(uri) ?? throw new IOException("The app that shared it gave nothing to read.");
        await AddAsync(name, type, stream);
    }

    public static async Task AddAsync(string? name, string? type, System.IO.Stream content)
    {
        if (string.IsNullOrWhiteSpace(name)) name = type?.StartsWith("image/") == true ? $"Photo {DateTime.Now:yyyy-MM-dd HHmm}" : "Shared file";
        if (System.IO.Path.GetExtension(name).Length < 2 && type is not null && MimeTypeMap.Singleton!.GetExtensionFromMimeType(type) is { Length: > 0 } extension)
            name += "." + extension;

        var isPhoto = type?.StartsWith("image/") == true
            || System.IO.Path.GetExtension(name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".heic" or ".heif";
        if (!isPhoto || type == "image/svg+xml")
        {
            await DriveHost.Instance.Shared.AddAsync(name, content);
            return;
        }

        var original = System.IO.Path.Combine(FileSystem.CacheDirectory, "photo-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var copy = File.Create(original)) await content.CopyToAsync(copy);
            using var jpeg = ToJpeg(original);
            await DriveHost.Instance.Shared.AddAsync(System.IO.Path.ChangeExtension(name, ".jpg"), jpeg);
        }
        finally
        {
            File.Delete(original);
        }
    }

    /// <summary>
    /// Any photo Android can show (HEIC included), upright and no bigger than needed. Made anew from the pixels, so the
    /// place it was taken and the camera's other details don't leave the phone.
    /// </summary>
    static MemoryStream ToJpeg(string path)
    {
        using var source = ImageDecoder.CreateSource(new Java.IO.File(path));
        using var bitmap = ImageDecoder.DecodeBitmap(source, new Shrink());
        var jpeg = new MemoryStream();
        bitmap.Compress(Bitmap.CompressFormat.Jpeg!, 88, jpeg);
        bitmap.Recycle();
        jpeg.Position = 0;
        return jpeg;
    }

    sealed class Shrink : Java.Lang.Object, ImageDecoder.IOnHeaderDecodedListener
    {
        public void OnHeaderDecoded(ImageDecoder decoder, ImageDecoder.ImageInfo info, ImageDecoder.Source source)
        {
            decoder.Allocator = ImageDecoderAllocator.Software; // a hardware bitmap can't be compressed
            var size = info.Size;
            var longer = Math.Max(size.Width, size.Height);
            if (longer <= MaxPhotoSide) return;
            var scale = (double)MaxPhotoSide / longer;
            decoder.SetTargetSize(Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)));
        }
    }
}
