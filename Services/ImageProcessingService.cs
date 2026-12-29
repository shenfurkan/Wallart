using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WallArt.Models;

namespace WallArt.Services;

/// <summary>
/// Resizes downloaded artwork to the target screen resolution, optionally overlays the
/// title/artist/source text, and saves the result as a JPEG in the local cache. Uses the
/// Windows GDI+ (System.Drawing) APIs so the app does not need a third-party imaging package.
/// </summary>
public class ImageProcessingService : IImageProcessingService, IDisposable
{
    private const long JpegQuality = 90L;

    private readonly string _cacheDirectory;
    private readonly ILogService _logService;
    private readonly IConfigurationService _configService;
    private readonly int _targetWidth;
    private readonly int _targetHeight;
    private readonly FontFamily _fontFamily;
    private readonly PrivateFontCollection? _fontCollection;
    private GCHandle _fontHandle;

    public ImageProcessingService(ILogService logService, IConfigurationService configService)
        : this(logService, configService, GetDefaultCacheDirectory())
    {
    }

    // Overload used by tests so they can write into a temporary folder and set a known target size.
    internal ImageProcessingService(ILogService logService, IConfigurationService configService, string cacheDirectory, int targetWidth = 0, int targetHeight = 0)
    {
        _logService = logService;
        _configService = configService;
        _cacheDirectory = cacheDirectory;
        if (!Directory.Exists(_cacheDirectory))
        {
            Directory.CreateDirectory(_cacheDirectory);
        }

        // Match the actual primary display instead of always generating a 4K file.
        // Screen bounds are physical pixels on a DPI-aware WPF process.
        if (targetWidth <= 0 || targetHeight <= 0)
        {
            (targetWidth, targetHeight) = GetPrimaryScreenSize();
        }
        _targetWidth = Math.Clamp(targetWidth, 640, 7680);
        _targetHeight = Math.Clamp(targetHeight, 360, 4320);

        // Load the embedded Google Sans font from memory. GDI+ requires the font bytes
        // to stay at a fixed address for as long as the PrivateFontCollection is alive.
        var assembly = System.Reflection.Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("WallArt.Font.GoogleSans-Regular.ttf");
        if (stream != null)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var fontBytes = ms.ToArray();
            _fontHandle = GCHandle.Alloc(fontBytes, GCHandleType.Pinned);

            _fontCollection = new PrivateFontCollection();
            _fontCollection.AddMemoryFont(_fontHandle.AddrOfPinnedObject(), fontBytes.Length);
            _fontFamily = _fontCollection.Families.Length > 0
                ? _fontCollection.Families[0]
                : new FontFamily("Segoe UI");
        }
        else
        {
            // Very unlikely fallback if the resource name ever changes.
            _fontFamily = new FontFamily("Segoe UI");
        }
    }

    private static string GetDefaultCacheDirectory()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        return Path.Combine(pictures, "Wallpaper Art");
    }

    private static (int Width, int Height) GetPrimaryScreenSize()
    {
        try
        {
            var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds;
            if (bounds is { Width: > 0, Height: > 0 })
                return (bounds.Value.Width, bounds.Value.Height);
        }
        catch
        {
            // Fall through to the 1080p default if display information is unavailable.
        }

        return (1920, 1080);
    }

    /// <summary>
    /// Decodes the downloaded bytes, fits them onto the target canvas, optionally draws the
    /// artwork info text, and writes the result into the local wallpaper cache.
    /// </summary>
    public Task<string> ProcessAndSaveArtworkAsync(byte[] imageBytes, ArtworkResult metadata, CancellationToken cancellationToken = default, bool showText = true, int targetWidth = 0, int targetHeight = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var outputWidth = targetWidth > 0 ? Math.Clamp(targetWidth, 640, 7680) : _targetWidth;
        var outputHeight = targetHeight > 0 ? Math.Clamp(targetHeight, 360, 4320) : _targetHeight;

        // Keep the input stream alive for the lifetime of the GDI+ Image. Asking it not to
        // validate the pixel data yet just reads the header, so oversized images are rejected
        // before doing a full decode.
        using var input = new MemoryStream(imageBytes, writable: false);
        using var source = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: false);
        if (source.Width <= 0 || source.Height <= 0)
            throw new InvalidOperationException("Unsupported or corrupted image data.");

        // Guard against decompression bombs relative to the chosen screen output size.
        var maxPixels = (long)outputWidth * outputHeight * 2;
        if ((long)source.Width * source.Height > maxPixels)
            throw new InvalidOperationException(
                $"Security: image dimensions {source.Width}×{source.Height} exceed safe limit.");

        // Camera/phone exports often rely on the EXIF orientation flag instead of rotating pixels.
        ApplyExifOrientation(source);

        _logService.LogInfo($"Processing image {source.Width}x{source.Height} -> {outputWidth}x{outputHeight}: {metadata.Title} by {metadata.Artist}");

        using var output = new Bitmap(outputWidth, outputHeight, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(output);

        // High-quality resampling and text smoothing; these are cheap for one image per update.
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.SmoothingMode = SmoothingMode.HighQuality;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.CompositingQuality = CompositingQuality.HighQuality;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        var targetRatio = (double)outputWidth / outputHeight;
        var sourceRatio = (double)source.Width / source.Height;
        var ratioDiff = Math.Abs(sourceRatio - targetRatio);

        // Normal ratios are cropped to fill the screen; very tall or wide pieces are
        // letterboxed on black so the artwork itself is not cut off too much.
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);

        if (ratioDiff <= 0.50)
        {
            var scale = Math.Max((double)outputWidth / source.Width, (double)outputHeight / source.Height);
            var cropWidth = (float)(outputWidth / scale);
            var cropHeight = (float)(outputHeight / scale);
            var srcX = (float)((source.Width - cropWidth) / 2);
            var srcY = (float)((source.Height - cropHeight) / 2);

            graphics.DrawImage(
                source,
                new Rectangle(0, 0, outputWidth, outputHeight),
                srcX,
                srcY,
                cropWidth,
                cropHeight,
                GraphicsUnit.Pixel,
                attributes);
        }
        else
        {
            var scale = Math.Min((double)outputWidth / source.Width, (double)outputHeight / source.Height);
            var drawWidth = (int)Math.Round(source.Width * scale);
            var drawHeight = (int)Math.Round(source.Height * scale);
            var x = (outputWidth - drawWidth) / 2;
            var y = (outputHeight - drawHeight) / 2;

            graphics.Clear(Color.Black);
            graphics.DrawImage(
                source,
                new Rectangle(x, y, drawWidth, drawHeight),
                0f,
                0f,
                source.Width,
                source.Height,
                GraphicsUnit.Pixel,
                attributes);
        }

        if (showText)
            DrawTypography(graphics, metadata, outputWidth, outputHeight);

        cancellationToken.ThrowIfCancellationRequested();

        var safeId = SecurityHelper.SanitizeId(metadata.Id);
        // Include the target size so multi-monitor renders of the same artwork do not collide.
        var filename = $"{DateTime.Now:yyyyMMdd_HHmmss}_{safeId}_{outputWidth}x{outputHeight}.jpg";

        // Verify the resolved path stays within the cache directory.
        var path = SecurityHelper.EnsurePathIsWithin(Path.Combine(_cacheDirectory, filename), _cacheDirectory);

        SaveJpeg(output, path);
        _logService.LogInfo($"Image saved to cache: {filename}");

        return Task.FromResult(path);
    }

    // Rotate/flip the decoded bitmap when EXIF orientation says the image is stored sideways.
    private void ApplyExifOrientation(Image image)
    {
        const int OrientationPropertyId = 0x0112;

        try
        {
            if (!image.PropertyIdList.Contains(OrientationPropertyId)) return;

            var property = image.GetPropertyItem(OrientationPropertyId);
            if (property?.Value == null || property.Value.Length < 2) return;

            var orientation = BitConverter.ToUInt16(property.Value, 0);
            var transform = orientation switch
            {
                2 => RotateFlipType.RotateNoneFlipX,
                3 => RotateFlipType.Rotate180FlipNone,
                4 => RotateFlipType.Rotate180FlipX,
                5 => RotateFlipType.Rotate90FlipX,
                6 => RotateFlipType.Rotate90FlipNone,
                7 => RotateFlipType.Rotate270FlipX,
                8 => RotateFlipType.Rotate270FlipNone,
                _ => RotateFlipType.RotateNoneFlipNone
            };

            if (transform != RotateFlipType.RotateNoneFlipNone)
                image.RotateFlip(transform);
        }
        catch (Exception ex)
        {
            // A broken EXIF block should not stop the wallpaper from being generated.
            _logService.LogWarning("Could not apply EXIF orientation; using the image as stored.", ex);
        }
    }

    private static void SaveJpeg(Bitmap image, string path)
    {
        var encoder = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(e => e.FormatID == ImageFormat.Jpeg.Guid);

        if (encoder == null)
        {
            // Should never happen on Windows, but keep a plain fallback just in case.
            image.Save(path, ImageFormat.Jpeg);
            return;
        }

        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
        image.Save(path, encoder, parameters);
    }

    // Strip control characters and Unicode bidi/RTL overrides from API-sourced strings.
    private static string SanitizeDisplayText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        // Remove C0/C1 controls and known bidirectional override code points.
        var cleaned = new string(input.Where(c =>
            !char.IsControl(c) &&
            c != '\u200B' && c != '\u202A' && c != '\u202B' &&
            c != '\u202C' && c != '\u202D' && c != '\u202E' &&
            c != '\u2066' && c != '\u2067' && c != '\u2069').ToArray());
        return cleaned.Length > 200 ? cleaned[..200] : cleaned;
    }

    private void DrawTypography(Graphics graphics, ArtworkResult metadata, int imageWidth, int imageHeight)
    {
        try
        {
            var paddingX = imageWidth * 0.03f;
            var paddingY = imageHeight * 0.03f;
            var maxTextWidth = (imageWidth * 0.55f) - paddingX;

            var text = $"{SanitizeDisplayText(metadata.Title)}\n" +
                       $"{SanitizeDisplayText(metadata.Artist)}\n" +
                       $"{SanitizeDisplayText(metadata.ProviderName)}";
            var fontSize = imageWidth * 0.02f;

            using var font = new Font(_fontFamily, fontSize, FontStyle.Regular, GraphicsUnit.Pixel);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Near,
                Trimming = StringTrimming.Word
            };

            var position = _configService.Current.TextPosition;
            var isRight = position == TextOverlayPosition.TopRight ||
                          position == TextOverlayPosition.BottomRight;
            var isBottom = position == TextOverlayPosition.BottomLeft ||
                           position == TextOverlayPosition.BottomRight;

            format.Alignment = isRight ? StringAlignment.Far : StringAlignment.Near;

            // Measure wrapped text first so bottom-anchored blocks sit above the bottom padding.
            var layoutArea = new SizeF(maxTextWidth, imageHeight);
            var measured = graphics.MeasureString(text, font, layoutArea, format);
            var blockWidth = maxTextWidth;
            var blockHeight = (float)Math.Ceiling(measured.Height) + 4f;

            var x = isRight ? imageWidth - paddingX - blockWidth : paddingX;
            var y = isBottom ? imageHeight - paddingY - blockHeight : paddingY;

            graphics.DrawString(
                text,
                font,
                Brushes.White,
                new RectangleF(x, y, blockWidth, blockHeight),
                format);
        }
        catch (Exception ex)
        {
            // Text is cosmetic; keep the wallpaper usable and leave a note in the log.
            _logService.LogWarning("Could not draw artwork text on the wallpaper.", ex);
        }
    }

    public void Dispose()
    {
        _fontCollection?.Dispose();
        if (_fontHandle.IsAllocated)
            _fontHandle.Free();
        GC.SuppressFinalize(this);
    }
}
