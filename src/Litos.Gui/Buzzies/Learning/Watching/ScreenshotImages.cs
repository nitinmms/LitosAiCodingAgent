using SkiaSharp;

namespace Litos.Gui.Buzzies.Learning.Watching;

/// <summary>A screenshot the user added, in the order it is shown to the model. Ids are s1, s2, …
/// so the model, the review page and observations.json all name it the same way.</summary>
public sealed record DemonstrationFrame(string Id, string FileName, byte[] Bytes, string? Note = null)
{
    /// <summary>Screenshots in file-name order (screenshot tools name files by time), numbered s1…</summary>
    public static IReadOnlyList<DemonstrationFrame> FromFiles(IEnumerable<string> paths) =>
        Ordered(paths).Select((path, i) => new DemonstrationFrame($"s{i + 1}", Path.GetFileName(path), File.ReadAllBytes(path))).ToList();

    /// <summary>The order screenshots are shown and sent in.</summary>
    public static IReadOnlyList<string> Ordered(IEnumerable<string> paths) =>
        paths.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
}

/// <summary>A screenshot that can't be used, with a sentence saying why.</summary>
public sealed class ScreenshotException(string message) : Exception(message);

/// <summary>A screenshot ready to send: re-encoded, so nothing from the original file but its
/// pixels leaves the machine.</summary>
public sealed record PreparedImage(string MediaType, byte[] Data, int Width, int Height);

/// <summary>
/// Checks and shrinks screenshots before they go to the model (Watching design §4, §5). The header
/// is read before anything is decoded, so a huge or fake image is refused cheaply; the image is then
/// shrunk to <see cref="MaxEdge"/> on its long side and re-encoded as PNG, which keeps Office text
/// crisp and drops any metadata the original carried.
/// </summary>
public static class ScreenshotImages
{
    public const int MaxFileBytes = 25 * 1024 * 1024;
    public const long MaxPixels = 40_000_000;
    public const int MaxEdge = 1568;

    private static readonly SKEncodedImageFormat[] Accepted =
        [SKEncodedImageFormat.Png, SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Bmp, SKEncodedImageFormat.Webp];

    /// <summary>The size a screenshot would be decoded at; throws when it can't be used. Cheap: no
    /// pixels are decoded, so page 1 can check each file as it is added.</summary>
    public static (int Width, int Height) Check(byte[] bytes, string fileName)
    {
        using var data = Data(bytes, fileName);
        using var codec = Codec(data, fileName);
        return (codec.Info.Width, codec.Info.Height);
    }

    public static PreparedImage Prepare(byte[] bytes, string fileName)
    {
        using var data = Data(bytes, fileName);
        using var codec = Codec(data, fileName);
        using var decoded = SKBitmap.Decode(codec)
            ?? throw new ScreenshotException($"{fileName} couldn't be read as a picture.");

        var (width, height) = Fit(decoded.Width, decoded.Height);
        using var resized = width == decoded.Width && height == decoded.Height
            ? null
            : decoded.Resize(decoded.Info.WithSize(width, height), new SKSamplingOptions(SKCubicResampler.Mitchell))
              ?? throw new ScreenshotException($"{fileName} couldn't be made smaller to send.");
        using var image = SKImage.FromBitmap(resized ?? decoded);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new ScreenshotException($"{fileName} couldn't be prepared to send.");
        return new PreparedImage("image/png", png.ToArray(), width, height);
    }

    /// <summary>The size an image is sent at: its own if it fits, otherwise shrunk so the long
    /// edge is <see cref="MaxEdge"/>, keeping the aspect ratio.</summary>
    public static (int Width, int Height) Fit(int width, int height)
    {
        var longEdge = Math.Max(width, height);
        if (longEdge <= MaxEdge)
            return (width, height);
        var scale = (double)MaxEdge / longEdge;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static SKData Data(byte[] bytes, string fileName)
    {
        if (bytes.Length == 0)
            throw new ScreenshotException($"{fileName} is empty.");
        if (bytes.Length > MaxFileBytes)
            throw new ScreenshotException($"{fileName} is larger than {MaxFileBytes / (1024 * 1024)} MB. Use a smaller screenshot.");
        return SKData.CreateCopy(bytes);
    }

    private static SKCodec Codec(SKData data, string fileName)
    {
        var codec = SKCodec.Create(data)
            ?? throw new ScreenshotException($"{fileName} isn't a picture Litos can read. Use PNG or JPEG screenshots.");
        // Read everything needed for a refusal before disposing: touching a disposed SKCodec is a
        // native use-after-free that takes the whole process down, not an exception.
        var format = codec.EncodedFormat;
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (!Accepted.Contains(format))
        {
            codec.Dispose();
            throw new ScreenshotException($"{fileName} isn't a PNG, JPEG, BMP or WebP picture.");
        }
        if ((long)width * height > MaxPixels)
        {
            codec.Dispose();
            throw new ScreenshotException($"{fileName} is {width} × {height} pixels, larger than Litos accepts. Use a screenshot of one window.");
        }
        return codec;
    }
}
