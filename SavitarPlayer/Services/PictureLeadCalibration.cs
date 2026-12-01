using System.Runtime.InteropServices;

namespace SavitarPlayer.Services;

/// <summary>One instant of playback: where the audio stream is, and how bright the picture is.</summary>
public readonly record struct PictureSample(double AudioPts, double Luma);

/// <summary>
/// Best alignment found between two captures. <see cref="Found"/> is false when
/// the traces could not be matched confidently, and the other values then only
/// describe how close it came — worth logging, never worth applying.
/// </summary>
public readonly record struct LeadMeasurement(
    double LagSeconds,
    double Correlation,
    int GeneratedSamples,
    int ReferenceSamples,
    bool Found);

/// <summary>
/// Measures the picture lead a frame generator adds, with nobody in the loop.
///
/// It samples the video window and mpv's audio clock while frames are being
/// generated, samples the same film window again with generation off, and
/// cross-correlates the two brightness traces. Every sample is a pair of
/// (audio position, picture brightness), so the shift that lines the two traces
/// up is exactly how far the generated picture runs ahead of the sound: a lead
/// compares the moving picture at one moment with the sound a
/// generator-free pipeline would have played at that moment.
///
/// Nothing here decodes or trusts the source. The window is read the way a
/// viewer sees it, and the audio position comes from mpv's own clock.
/// </summary>
internal static class PictureLeadCalibration
{
    /// <summary>Leads outside this range mean the measurement, not the pipeline, went wrong.</summary>
    public const double MaxLeadSeconds = 2.0;

    // A small capture: brightness, not detail, is what gets correlated, and the
    // card is busy generating frames while this runs.
    private const int SampleWidth = 320;
    private const int SampleHeight = 180;
    private const double GridStep = 0.02;
    private const double DeltaWindow = 0.04;

    /// <summary>
    /// Records (audio position, picture brightness) pairs from one window for
    /// <paramref name="duration"/>. Samples whose audio position is unavailable -
    /// a pause, a seek, a restart - are skipped rather than guessed.
    /// </summary>
    public static async Task<List<PictureSample>> RecordAsync(
        IntPtr hwnd,
        Func<Task<double?>> readAudioPts,
        TimeSpan duration,
        CancellationToken token)
    {
        var samples = new List<PictureSample>();
        if (hwnd == IntPtr.Zero)
            return samples;

        // The picture is read as fast as a capture takes, the audio clock on its
        // own thread: a round trip to mpv costs longer than a frame, and waiting
        // for it would sample the picture too slowly to correlate against. Both
        // traces are stamped with the same clock and joined afterwards, so the
        // fixed cost of asking mpv cancels out between the two captures.
        var audio = new List<(double Time, double Pts)>();
        var picture = new List<(double Time, double Luma)>();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var poller = Task.Run(async () =>
        {
            while (clock.Elapsed < duration && !token.IsCancellationRequested)
            {
                var asked = clock.Elapsed.TotalSeconds;
                var pts = await readAudioPts().ConfigureAwait(false);
                var answered = clock.Elapsed.TotalSeconds;
                if (pts is { } value)
                {
                    lock (audio)
                        audio.Add(((asked + answered) / 2, value));
                }
                else
                {
                    await Task.Delay(10, CancellationToken.None).ConfigureAwait(false);
                }
            }
        });

        while (clock.Elapsed < duration && !token.IsCancellationRequested)
        {
            var at = clock.Elapsed.TotalSeconds;
            if (CaptureLuma(hwnd) is { } brightness)
                picture.Add((at, brightness));

            await Task.Delay(8, CancellationToken.None).ConfigureAwait(false);
        }

        await poller.ConfigureAwait(false);

        // Join the two traces on the shared clock: the audio position at the
        // moment each picture sample was taken.
        List<(double Time, double Pts)> timeline;
        lock (audio)
            timeline = audio.Where(entry => entry.Pts > 0).OrderBy(entry => entry.Time).ToList();

        if (timeline.Count < 4)
            return samples;

        foreach (var (time, luma) in picture)
        {
            var pts = InterpolateClock(timeline, time);
            if (pts is { } audioPts)
                samples.Add(new PictureSample(audioPts, luma));
        }

        return samples;
    }

    /// <summary>Audio position at one instant, read off the sampled clock.</summary>
    private static double? InterpolateClock(List<(double Time, double Pts)> timeline, double time)
    {
        if (time <= timeline[0].Time || time >= timeline[^1].Time)
            return null;

        var low = 0;
        var high = timeline.Count - 1;
        while (high - low > 1)
        {
            var mid = (low + high) / 2;
            if (timeline[mid].Time <= time)
                low = mid;
            else
                high = mid;
        }

        var left = timeline[low];
        var right = timeline[high];
        var width = right.Time - left.Time;
        if (width <= 0)
            return left.Pts;

        var t = (time - left.Time) / width;
        return left.Pts + (right.Pts - left.Pts) * t;
    }

    /// <summary>
    /// The shift, in seconds, that lines the generated trace up with the
    /// reference one. Positive means the generated picture runs ahead of the
    /// sound and the audio delay needs that much more. Null when the two traces
    /// cannot be matched confidently (a still scene, a paused player, too few
    /// samples).
    /// </summary>
    public static LeadMeasurement Measure(
        IReadOnlyList<PictureSample> generated,
        IReadOnlyList<PictureSample> reference)
    {
        var counts = new LeadMeasurement(0, 0, generated.Count, reference.Count, false);
        if (generated.Count < 40 || reference.Count < 40)
            return counts;

        // Only the stretch of film both captures cover can be compared, and the
        // grid has to stop short of the end by one brightness window.
        var start = Math.Max(generated[0].AudioPts, reference[0].AudioPts);
        var end = Math.Min(generated[^1].AudioPts, reference[^1].AudioPts);
        var count = (int)((end - start - DeltaWindow) / GridStep);
        if (count < 60)
            return counts;

        var genDelta = BuildDeltaSeries(generated, start, count);
        var refDelta = BuildDeltaSeries(reference, start, count);
        if (genDelta is null || refDelta is null)
            return counts;
        var maxShift = (int)Math.Round(0.6 / GridStep);
        var best = (Lag: 0.0, R: double.NegativeInfinity);

        for (var shift = -maxShift; shift <= maxShift; shift++)
        {
            var r = Correlate(genDelta, refDelta, shift, count);
            if (r is { } value && value > best.R)
                best = (shift * GridStep, value);
        }

        // A genuine match on real film footage sits far above this; below it the
        // scene was too still, or the captures did not cover the same content.
        return new LeadMeasurement(
            Math.Round(best.Lag, 3), best.R, generated.Count, reference.Count, best.R >= 0.5);
    }

    /// <summary>
    /// Brightness change over <see cref="DeltaWindow"/> on a fixed grid of audio
    /// positions, so two captures of the same footage can be compared even though
    /// neither sampled at exactly the same moments.
    /// </summary>
    private static double[]? BuildDeltaSeries(
        IReadOnlyList<PictureSample> samples, double start, int count)
    {
        var series = new double[count];
        for (var i = 0; i < count; i++)
        {
            var later = start + DeltaWindow + i * GridStep;
            var earlier = later - DeltaWindow;
            var a = Interpolate(samples, later);
            var b = Interpolate(samples, earlier);
            if (a is null || b is null)
                return null;

            series[i] = a.Value - b.Value;
        }

        return series;
    }

    private static double? Interpolate(IReadOnlyList<PictureSample> samples, double pts)
    {
        if (pts <= samples[0].AudioPts || pts >= samples[^1].AudioPts)
            return null;

        var low = 0;
        var high = samples.Count - 1;
        while (high - low > 1)
        {
            var mid = (low + high) / 2;
            if (samples[mid].AudioPts <= pts)
                low = mid;
            else
                high = mid;
        }

        var left = samples[low];
        var right = samples[high];
        var width = right.AudioPts - left.AudioPts;
        if (width <= 0)
            return left.Luma;

        var t = (pts - left.AudioPts) / width;
        return left.Luma + (right.Luma - left.Luma) * t;
    }

    /// <summary>
    /// Pearson correlation of <paramref name="generated"/>[i] against
    /// <paramref name="reference"/>[i + shift], over the overlap.
    /// </summary>
    private static double? Correlate(double[] generated, double[] reference, int shift, int count)
    {
        var from = Math.Max(0, -shift);
        var to = Math.Min(count, count - shift);
        var n = to - from;
        if (n < 60)
            return null;

        double sumX = 0, sumY = 0, sumXy = 0, sumXx = 0, sumYy = 0;
        for (var i = from; i < to; i++)
        {
            var x = generated[i];
            var y = reference[i + shift];
            sumX += x;
            sumY += y;
            sumXy += x * y;
            sumXx += x * x;
            sumYy += y * y;
        }

        var covariance = sumXy - sumX * sumY / n;
        var varianceX = sumXx - sumX * sumX / n;
        var varianceY = sumYy - sumY * sumY / n;
        if (varianceX <= 1e-6 || varianceY <= 1e-6)
            return null;

        return covariance / Math.Sqrt(varianceX * varianceY);
    }

    /// <summary>
    /// Mean brightness of what the window is showing right now, read through the
    /// desktop so it is the picture the viewer sees rather than whatever the
    /// player thinks it presented.
    /// </summary>
    private static double? CaptureLuma(IntPtr hwnd)
    {
        if (!GetClientRect(hwnd, out var rect))
            return null;

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
            return null;

        var origin = default(POINT);
        if (!ClientToScreen(hwnd, ref origin))
            return null;

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return null;

        var memoryDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, SampleWidth, SampleHeight);
        var previous = bitmap != IntPtr.Zero ? SelectObject(memoryDc, bitmap) : IntPtr.Zero;

        try
        {
            if (memoryDc == IntPtr.Zero || bitmap == IntPtr.Zero || previous == IntPtr.Zero)
                return null;

            // Nearest-neighbour: only brightness matters here, and half-toning a
            // 4K window costs more than a frame, which starves the sampling.
            SetStretchBltMode(memoryDc, COLORONCOLOR);
            if (!StretchBlt(
                    memoryDc, 0, 0, SampleWidth, SampleHeight,
                    screenDc, origin.X, origin.Y, width, height, SRCCOPY))
            {
                return null;
            }

            return ReadMeanLuma(memoryDc, bitmap);
        }
        finally
        {
            if (previous != IntPtr.Zero)
                SelectObject(memoryDc, previous);
            if (bitmap != IntPtr.Zero)
                DeleteObject(bitmap);
            if (memoryDc != IntPtr.Zero)
                DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static double? ReadMeanLuma(IntPtr dc, IntPtr bitmap)
    {
        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = SampleWidth,
                biHeight = -SampleHeight, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            }
        };

        var stride = SampleWidth * 4;
        var pixels = new byte[stride * SampleHeight];
        if (GetDIBits(dc, bitmap, 0, (uint)SampleHeight, pixels, ref info, DIB_RGB_COLORS) == 0)
            return null;

        double total = 0;
        var counted = 0;
        for (var y = 0; y < SampleHeight; y += 2)
        {
            for (var x = 0; x < SampleWidth; x += 2)
            {
                var offset = y * stride + x * 4;
                total += 0.0722 * pixels[offset] + 0.7152 * pixels[offset + 1] + 0.2126 * pixels[offset + 2];
                counted++;
            }
        }

        return counted == 0 ? null : total / counted;
    }

    private const int SRCCOPY = 0x00CC0020;
    private const int COLORONCOLOR = 3;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hDc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDc, IntPtr handle);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(
        IntPtr destDc, int destX, int destY, int destWidth, int destHeight,
        IntPtr sourceDc, int sourceX, int sourceY, int sourceWidth, int sourceHeight,
        int rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hDc, int mode);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hDc, IntPtr bitmap, uint start, uint lines, byte[] bits,
        ref BITMAPINFO info, uint usage);
}
