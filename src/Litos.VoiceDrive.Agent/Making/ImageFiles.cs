using SkiaSharp;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>An image ready to put in a document: no bigger than it needs to be, turned the right way up, as PNG or JPEG.</summary>
public sealed record ImageBytes(byte[] Data, int Width, int Height, bool Png)
{
    public const int MaxSide = 1600;

    public string ContentType => Png ? "image/png" : "image/jpeg";

    public static ImageBytes Load(string path)
    {
        using var codec = SKCodec.Create(path) ?? throw new MakeProblem($"\"{Path.GetFileName(path)}\" isn't an image Litos can read.");
        using var decoded = SKBitmap.Decode(codec) ?? throw new MakeProblem($"\"{Path.GetFileName(path)}\" couldn't be decoded.");
        using var upright = Upright(decoded, codec.EncodedOrigin);
        var scale = Math.Min(1f, (float)MaxSide / Math.Max(upright.Width, upright.Height));
        var png = codec.EncodedFormat == SKEncodedImageFormat.Png;
        if (scale >= 1 && codec.EncodedOrigin == SKEncodedOrigin.TopLeft
            && codec.EncodedFormat is SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg)
            return new ImageBytes(File.ReadAllBytes(path), upright.Width, upright.Height, png);
        var (w, h) = ((int)Math.Max(1, upright.Width * scale), (int)Math.Max(1, upright.Height * scale));
        using var resized = upright.Resize(new SKImageInfo(w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)) ?? upright.Copy();
        using var image = SKImage.FromBitmap(resized);
        using var data = image.Encode(png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, 85);
        return new ImageBytes(data.ToArray(), w, h, png);
    }

    public static ImageBytes FromPng(byte[] png, int width, int height) => new(png, width, height, true);

    static SKBitmap Upright(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft) return bitmap.Copy();
        var turned = origin is SKEncodedOrigin.RightTop or SKEncodedOrigin.LeftBottom or SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightBottom;
        var result = new SKBitmap(turned ? bitmap.Height : bitmap.Width, turned ? bitmap.Width : bitmap.Height);
        using var canvas = new SKCanvas(result);
        canvas.SetMatrix(origin switch
        {
            SKEncodedOrigin.TopRight => SKMatrix.CreateScale(-1, 1, bitmap.Width / 2f, 0),
            SKEncodedOrigin.BottomRight => SKMatrix.CreateRotationDegrees(180, bitmap.Width / 2f, bitmap.Height / 2f),
            SKEncodedOrigin.BottomLeft => SKMatrix.CreateScale(1, -1, 0, bitmap.Height / 2f),
            SKEncodedOrigin.RightTop => SKMatrix.CreateTranslation(bitmap.Height, 0).PreConcat(SKMatrix.CreateRotationDegrees(90)),
            SKEncodedOrigin.LeftBottom => SKMatrix.CreateTranslation(0, bitmap.Width).PreConcat(SKMatrix.CreateRotationDegrees(270)),
            _ => SKMatrix.Identity, // the mirrored turns are rare enough to leave
        });
        canvas.DrawBitmap(bitmap, 0, 0);
        return result;
    }
}
