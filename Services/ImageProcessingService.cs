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
/// Resizes downloaded artwork to a 4K canvas, optionally overlays the title/artist/source
/// text, and saves the result as a JPEG in the local cache. Uses the Windows GDI+
/// (System.Drawing) APIs so the app does not need a third-party imaging package.
/// </summary>
public class ImageProcessingService : IImageProcessingService, IDisposable
{
    private const int TargetWidth = 3840;
    private const int TargetHeight = 2160;
    private const long MaxPixels = (long)TargetWidth * TargetHeight * 2;
    private const long JpegQuality = 90L;

    private readonly string _cacheDirectory;
    private readonly ILogService _logService;
    private readonly IConfigurationService _configService;
    private readonly FontFamily _fontFamily;
    private readonly PrivateFontCollection? _fontCollection;
    private GCHandle _fontHandle;

    public ImageProcessingService(ILogService logService, IConfigurationService configService)
    {
        _logService = logService;
        _configService = configService;

        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        _cacheDirectory = Path.Combine(pictures, "Wallpaper Art");
        if (!Directory.Exists(_cacheDirectory))
        {
            Directory.CreateDirectory(_cacheDirectory);
        }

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

    /// <summary>
    /// Decodes the downloaded bytes, fits them onto a 4K canvas, optionally draws the
    /// artwork info text, and writes the result into the local wallpaper cache.
    /// </summary>
    public Task<string> ProcessAndSaveArtworkAsync(byte[] imageBytes, ArtworkResult metadata, CancellationToken cancellationToken = default, bool showText = true)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Keep the input stream alive for the lifetime of the GDI+ Image. Asking it not to
        // validate the pixel data yet just reads the header, so oversized images are rejected
        // before doing a full decode.
        using var input = new MemoryStream(imageBytes, writable: false);
        using var source = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: false);
        if (source.Width <= 0 || source.Height <= 0)
            throw new InvalidOperationException("Unsupported or corrupted image data.");
        if ((long)source.Width * source.Height > MaxPixels)
            throw new InvalidOperationException(
                $"Security: image dimensions {source.Width}×{source.Height} exceed safe limit.");

        _logService.LogInfo($"Processing image {source.Width}x{source.Height}: {metadata.Title} by {metadata.Artist}");

        using var output = new Bitmap(TargetWidth, TargetHeight, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(output);

        // High-quality resampling and text smoothing; these are cheap for one image per update.
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.SmoothingMode = SmoothingMode.HighQuality;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.CompositingQuality = CompositingQuality.HighQuality;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        var targetRatio = (double)TargetWidth / TargetHeight;
        var sourceRatio = (double)source.Width / source.Height;
        var ratioDiff = Math.Abs(sourceRatio - targetRatio);

        // Normal ratios are cropped to fill the screen; very tall or wide pieces are
        // letterboxed on black so the artwork itself is not cut off too much.
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);

        if (ratioDiff <= 0.50)
        {
            var scale = Math.Max((double)TargetWidth / source.Width, (double)TargetHeight / source.Height);
            var cropWidth = (float)(TargetWidth / scale);
            var cropHeight = (float)(TargetHeight / scale);
            var srcX = (float)((source.Width - cropWidth) / 2);
            var srcY = (float)((source.Height - cropHeight) / 2);

            graphics.DrawImage(
                source,
                new Rectangle(0, 0, TargetWidth, TargetHeight),
                srcX,
                srcY,
                cropWidth,
                cropHeight,
                GraphicsUnit.Pixel,
                attributes);
        }
        else
        {
            var scale = Math.Min((double)TargetWidth / source.Width, (double)TargetHeight / source.Height);
            var drawWidth = (int)Math.Round(source.Width * scale);
            var drawHeight = (int)Math.Round(source.Height * scale);
            var x = (TargetWidth - drawWidth) / 2;
            var y = (TargetHeight - drawHeight) / 2;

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
            DrawTypography(graphics, metadata);

        cancellationToken.ThrowIfCancellationRequested();

        var safeId = SecurityHelper.SanitizeId(metadata.Id);
        var filename = $"{DateTime.Now:yyyyMMdd_HHmmss}_{safeId}.jpg";

        // Verify the resolved path stays within the cache directory.
        var path = SecurityHelper.EnsurePathIsWithin(Path.Combine(_cacheDirectory, filename), _cacheDirectory);

        SaveJpeg(output, path);
        _logService.LogInfo($"Image saved to cache: {filename}");

        return Task.FromResult(path);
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

    private void DrawTypography(Graphics graphics, ArtworkResult metadata)
    {
        try
        {
            var imageWidth = TargetWidth;
            var imageHeight = TargetHeight;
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
