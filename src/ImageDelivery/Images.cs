using SkiaSharp;

namespace ImageDelivery;

public static class Images
{
    public static readonly string[] Formats = ["jpeg", "png", "webp"];
    public static string? ExtensionFormat(string path) => Path.GetExtension(path).ToLowerInvariant() switch { ".jpg" or ".jpeg" => "jpeg", ".png" => "png", ".webp" => "webp", _ => null };
    public static string Format(SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Jpeg => "jpeg", SKEncodedImageFormat.Png => "png", SKEncodedImageFormat.Webp => "webp",
        _ => throw new ToolException("UNSUPPORTED_FORMAT", "Only JPEG, PNG and static WebP are supported.")
    };
    public static void ValidateCodec(SKCodec codec)
    {
        _ = Format(codec.EncodedFormat);
        if (codec.FrameCount > 1) throw new ToolException("ANIMATED_IMAGE", "Animated images are unsupported.");
        if (codec.Info.Width <= 0 || codec.Info.Height <= 0 || (long)codec.Info.Width * codec.Info.Height > 40_000_000)
            throw new ToolException("IMAGE_TOO_LARGE", "Image exceeds the 40 megapixel limit.");
        if (codec.Info.ColorSpace is { IsSrgb: false }) throw new ToolException("UNSUPPORTED_COLOR_SPACE", "Only sRGB images are supported.");
    }
    public static ImageInfo Info(string path, string root)
    {
        Paths.Absolute(path);
        using var stream = File.OpenRead(path);
        var length = stream.Length;
        using var codec = SKCodec.Create(stream) ?? throw new ToolException("INVALID_IMAGE", "Cannot decode image header.");
        ValidateCodec(codec);
        var swap = (int)codec.EncodedOrigin >= 5;
        return new(path, Path.GetRelativePath(root, path), Format(codec.EncodedFormat), swap ? codec.Info.Height : codec.Info.Width,
            swap ? codec.Info.Width : codec.Info.Height, length, codec.Info.AlphaType != SKAlphaType.Opaque);
    }
    public static SKBitmap Decode(string path)
    {
        Paths.Absolute(path);
        using var stream = File.OpenRead(path);
        using var codec = SKCodec.Create(stream) ?? throw new ToolException("INVALID_IMAGE", "Cannot decode image.");
        ValidateCodec(codec);
        var bitmap = new SKBitmap(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            bitmap.Dispose();
            throw new ToolException("INVALID_IMAGE", "Image pixels are incomplete or corrupt.");
        }
        var origin = (int)codec.EncodedOrigin;
        if (origin == 1) return bitmap;
        var result = new SKBitmap(origin >= 5 ? bitmap.Height : bitmap.Width, origin >= 5 ? bitmap.Width : bitmap.Height);
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            var (dx, dy) = origin switch
            {
                2 => (bitmap.Width - 1 - x, y), 3 => (bitmap.Width - 1 - x, bitmap.Height - 1 - y),
                4 => (x, bitmap.Height - 1 - y), 5 => (y, x), 6 => (bitmap.Height - 1 - y, x),
                7 => (bitmap.Height - 1 - y, bitmap.Width - 1 - x), 8 => (y, bitmap.Width - 1 - x), _ => (x, y)
            };
            result.SetPixel(dx, dy, bitmap.GetPixel(x, y));
        }
        bitmap.Dispose();
        return result;
    }
    public static (int Width, int Height) Dimensions(int width, int height, Resize r)
    {
        if (r.Mode != "fit") return (r.Width, r.Height);
        var scale = Math.Min((double)r.Width / width, (double)r.Height / height);
        if (!r.AllowUpscale) scale = Math.Min(scale, 1);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
    public static byte[] Process(string source, Preset preset)
    {
        using var bitmap = Decode(source);
        var r = preset.Resize;
        var (width, height) = Dimensions(bitmap.Width, bitmap.Height, r);
        var scale = r.Mode == "crop" ? Math.Max((double)width / bitmap.Width, (double)height / bitmap.Height) : Math.Min((double)width / bitmap.Width, (double)height / bitmap.Height);
        if (!r.AllowUpscale && r.Mode == "crop" && scale > 1) throw new ToolException("UPSCALE_REQUIRED", "Crop requires upscaling, but allow_upscale is false.");
        if (!r.AllowUpscale) scale = Math.Min(scale, 1);
        using var output = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(output))
        {
            canvas.Clear(SKColor.Parse(r.Background));
            var dw = (float)(bitmap.Width * scale);
            var dh = (float)(bitmap.Height * scale);
            using var image = SKImage.FromBitmap(bitmap);
            canvas.DrawImage(image, SKRect.Create((width - dw) / 2, (height - dh) / 2, dw, dh), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        }
        using var encodedImage = SKImage.FromBitmap(output);
        var format = preset.Encoding.Format switch { "jpeg" => SKEncodedImageFormat.Jpeg, "png" => SKEncodedImageFormat.Png, _ => SKEncodedImageFormat.Webp };
        byte[] bytes = [];
        for (var quality = preset.Encoding.Quality; quality >= preset.Encoding.MinQuality; quality--)
        {
            using var data = encodedImage.Encode(format, quality) ?? throw new ToolException("ENCODE_FAILED", "Image encoding failed.");
            bytes = data.ToArray();
            if (format == SKEncodedImageFormat.Png || preset.Encoding.MaxBytes is null || bytes.LongLength <= preset.Encoding.MaxBytes) break;
        }
        return bytes;
    }
    public static Preset LoadPreset(string path)
    {
        var p = Json.Read<Preset>(Paths.Absolute(path));
        if (p.SchemaVersion != 1 || string.IsNullOrWhiteSpace(p.Id) || p.Resize is null || p.Encoding is null || p.Naming is null || p.InputFormats is null || p.InputFormats.Length == 0 || p.InputFormats.Any(f => !Formats.Contains(f))) throw new ToolException("INVALID_PRESET", "Invalid preset version, ID or input formats.");
        var r = p.Resize;
        var e = p.Encoding;
        var n = p.Naming;
        if (r.Width <= 0 || r.Height <= 0 || (long)r.Width * r.Height > 40_000_000 || r.Mode is not ("fit" or "pad" or "crop") || r.Background is null || !System.Text.RegularExpressions.Regex.IsMatch(r.Background, "^#[0-9a-fA-F]{6}$")) throw new ToolException("INVALID_PRESET", "Invalid resize configuration (RGB background and <= 40 megapixels required).");
        if (!Formats.Contains(e.Format) || e.Quality is < 1 or > 100 || e.MinQuality < 1 || e.MinQuality > e.Quality || e.MaxBytes is <= 0) throw new ToolException("INVALID_PRESET", "Invalid encoding configuration.");
        if (n.Mode is not ("original" or "sku") || n.SequenceStart < 0 || n.SequenceDigits is < 1 or > 9) throw new ToolException("INVALID_PRESET", "Invalid naming configuration.");
        return p;
    }
}
