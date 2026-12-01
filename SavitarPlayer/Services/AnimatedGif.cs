using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SavitarPlayer.Services;

/// <summary>
/// An animated GIF decoded into composited frames, so photo mode can swap them
/// on a timer instead of showing the first frame as a still. Frames are built
/// once, on load: GIF sub-frames carry only their changed rectangle, so the
/// canvas has to be accumulated (and disposed of) exactly as a viewer does.
/// </summary>
internal sealed class AnimatedGif
{
    /// <summary>Ceiling on the composed canvases (frame count x canvas pixels).
    /// A long GIF is scaled down rather than holding a full screen per frame.</summary>
    private const long PixelBudget = 64_000_000;

    private AnimatedGif(List<BitmapSource> frames, List<TimeSpan> delays)
    {
        Frames = frames;
        Delays = delays;
    }

    public IReadOnlyList<BitmapSource> Frames { get; }

    /// <summary>How long each frame stays on screen, indexed like <see cref="Frames"/>.</summary>
    public IReadOnlyList<TimeSpan> Delays { get; }

    public int Width => Frames[0].PixelWidth;

    public int Height => Frames[0].PixelHeight;

    public static bool IsGif(string path)
        => string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>Composited frames, or null when the file is missing, unreadable,
    /// or a single-frame (still) GIF - the caller then shows it as a photo.</summary>
    public static AnimatedGif? TryLoad(string path)
    {
        if (!IsGif(path))
            return null;

        try
        {
            var decoder = new GifBitmapDecoder(
                new Uri(path, UriKind.Absolute),
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            var source = decoder.Frames;
            if (source.Count < 2)
                return null;

            // Read every frame's rectangle and timing first: the canvas size and
            // the scale guard both depend on the whole file.
            var geometry = new FrameBox[source.Count];
            var canvasWidth = 0;
            var canvasHeight = 0;
            for (var i = 0; i < source.Count; i++)
            {
                var frame = source[i];
                var metadata = frame.Metadata as BitmapMetadata;
                var box = new FrameBox(
                    Math.Max(0, QueryInt(metadata, "/imgdesc/Left")),
                    Math.Max(0, QueryInt(metadata, "/imgdesc/Top")),
                    frame.PixelWidth,
                    frame.PixelHeight,
                    QueryInt(metadata, "/grctlext/Disposal"),
                    QueryInt(metadata, "/grctlext/Delay", 10));
                geometry[i] = box;
                canvasWidth = Math.Max(canvasWidth, box.Left + box.Width);
                canvasHeight = Math.Max(canvasHeight, box.Top + box.Height);
            }

            if (canvasWidth <= 0 || canvasHeight <= 0)
                return null;

            var scale = 1.0;
            var wanted = (long)canvasWidth * canvasHeight * source.Count;
            if (wanted > PixelBudget)
                scale = Math.Sqrt((double)PixelBudget / wanted);

            if (scale < 1)
            {
                canvasWidth = Math.Max(1, (int)Math.Round(canvasWidth * scale));
                canvasHeight = Math.Max(1, (int)Math.Round(canvasHeight * scale));
            }

            var canvas = new byte[canvasWidth * canvasHeight * 4];
            var frames = new List<BitmapSource>(source.Count);
            var delays = new List<TimeSpan>(source.Count);
            byte[]? beforeFrame = null;

            for (var i = 0; i < source.Count; i++)
            {
                var box = geometry[i];
                var left = box.Left;
                var top = box.Top;

                BitmapSource frame = new FormatConvertedBitmap(source[i], PixelFormats.Pbgra32, null, 0);
                if (scale < 1)
                {
                    frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
                    left = (int)Math.Round(left * scale);
                    top = (int)Math.Round(top * scale);
                }
                frame.Freeze();

                // "Restore to previous" needs the state that came before this
                // frame was drawn, saved while that state is still intact.
                if (box.Disposal == 3)
                    beforeFrame = (byte[])canvas.Clone();

                var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
                frame.CopyPixels(pixels, frame.PixelWidth * 4, 0);
                Blend(canvas, canvasWidth, canvasHeight, pixels, frame.PixelWidth, frame.PixelHeight, left, top);

                // Create copies the pixels, so later frames can keep drawing
                // into the same canvas.
                var composed = BitmapSource.Create(
                    canvasWidth, canvasHeight, 96, 96, PixelFormats.Pbgra32, null, (byte[])canvas.Clone(), canvasWidth * 4);
                composed.Freeze();
                frames.Add(composed);

                // Browsers treat a 0 or 1/100 s delay as 100 ms; a bare 0 would
                // otherwise spin the timer as fast as the dispatcher allows.
                var delay = box.DelayCentiseconds <= 1 ? 100 : box.DelayCentiseconds * 10;
                delays.Add(TimeSpan.FromMilliseconds(delay));

                if (box.Disposal == 2)
                {
                    Array.Clear(canvas);
                }
                else if (box.Disposal == 3 && beforeFrame is not null)
                {
                    canvas = beforeFrame;
                    beforeFrame = null;
                }
            }

            AppLog.Write($"gif decoded: {Path.GetFileName(path)} {canvasWidth}x{canvasHeight} {frames.Count} frame(s)");
            return new AnimatedGif(frames, delays);
        }
        catch (Exception ex)
        {
            AppLog.Write($"gif decode failed ({path}): {ex.Message}");
            return null;
        }
    }

    /// <summary>Source-over composite of a premultiplied frame onto the canvas.</summary>
    private static void Blend(
        byte[] canvas, int canvasWidth, int canvasHeight,
        byte[] source, int width, int height, int left, int top)
    {
        var maxX = Math.Min(width, canvasWidth - left);
        var maxY = Math.Min(height, canvasHeight - top);
        for (var y = 0; y < maxY; y++)
        {
            var sourceRow = y * width * 4;
            var canvasRow = ((y + top) * canvasWidth + left) * 4;
            for (var x = 0; x < maxX; x++)
            {
                var s = sourceRow + x * 4;
                var d = canvasRow + x * 4;
                var alpha = source[s + 3];
                if (alpha == 0)
                    continue;

                if (alpha == 255)
                {
                    canvas[d] = source[s];
                    canvas[d + 1] = source[s + 1];
                    canvas[d + 2] = source[s + 2];
                    canvas[d + 3] = 255;
                    continue;
                }

                var inverse = 255 - alpha;
                canvas[d] = (byte)(source[s] + (canvas[d] * inverse + 127) / 255);
                canvas[d + 1] = (byte)(source[s + 1] + (canvas[d + 1] * inverse + 127) / 255);
                canvas[d + 2] = (byte)(source[s + 2] + (canvas[d + 2] * inverse + 127) / 255);
                canvas[d + 3] = (byte)(alpha + (canvas[d + 3] * inverse + 127) / 255);
            }
        }
    }

    private static int QueryInt(BitmapMetadata? metadata, string query, int fallback = 0)
    {
        if (metadata is null)
            return fallback;

        try
        {
            var value = metadata.GetQuery(query);
            return value is null ? fallback : Convert.ToInt32(value);
        }
        catch
        {
            return fallback;
        }
    }

    private readonly record struct FrameBox(
        int Left, int Top, int Width, int Height, int Disposal, int DelayCentiseconds);
}
