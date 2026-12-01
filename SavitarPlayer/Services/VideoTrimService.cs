using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SavitarPlayer.Services;

/// <summary>
/// Runs the ffmpeg binary found on the machine to cut a segment out of a
/// video file for the Trim / clip feature. The lossless tier stream-copies the
/// requested window (<c>-ss ... -t ... -i ... -c copy -avoid_negative_ts
/// make_zero</c>, keyframe-aligned); the downscale tiers scale to a height
/// strictly below the source before a hardware-accelerated encode — NVENC →
/// AMF → QSV — with a <c>libx264 -crf 18 -preset fast</c> fallback. A
/// frame-accurate re-encode of the original resolution is offered for the
/// Original tier, since a stream copy can only cut on keyframes.
/// </summary>
public static class VideoTrimService
{
    /// <summary>
    /// Whether this export can be a stream copy. A file on disk is remuxed when
    /// its container can hold the source codec; a network source never is.
    ///
    /// An HLS or DASH address arrives as segments of an MPEG-TS or fragmented
    /// MP4 stream, so its timestamps start wherever the segment does and the
    /// codec is only what mpv reported for the variant it happened to pick. A
    /// copy of that is a clip that stutters at the seam or does not play at all
    /// - and the codec check can pass on it, which is what made the Original tier
    /// look safe for a stream. Re-encoding asks for the window, decodes it and
    /// writes a file whose timestamps it owns (2026-11-30).
    /// </summary>
    public static bool CanStreamCopy(string input, ExportFormat format, string? sourceCodec)
        => !MediaFormats.IsNetworkUrl(input) && ExportFormats.CanStreamCopy(format, sourceCodec);

    /// <summary>Sample rate for the waveform peak pass. A peak envelope at
    /// 2,000 buckets needs nothing like CD rate: 8 kHz still gives ~20 samples
    /// per pixel on the busiest timeline and moves 5.5x less data through the
    /// pipe than 44.1 kHz.</summary>
    public const int WaveformSampleRate = 8000;

    /// <summary>Number of peak buckets the waveform is reduced to.</summary>
    public const int WaveformBucketCount = 2000;

    private static readonly Regex TimeRegex =
        new("time=(\\d+):(\\d+):(\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);

    private static readonly Regex OutTimeMsRegex =
        new("out_time_ms=(\\d+)", RegexOptions.Compiled);

    /// <summary>Locates an ffmpeg executable in the usual places. The bundled
    /// player carries no standalone ffmpeg (mpv embeds it), so this picks up
    /// a real ffmpeg install: the app directory, the LocalAppData folder, the
    /// user profile, Program Files and finally the PATH.</summary>
    public static string? FindFfmpeg()
    {
        var roots = new List<string>
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "mpv"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SavitarPlayer"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ffmpeg", "bin"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ffmpeg", "bin"),
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root))
                continue;
            try
            {
                if (File.Exists(Path.Combine(root, "ffmpeg.exe")))
                    return Path.Combine(root, "ffmpeg.exe");
            }
            catch
            {
                // Unreadable/odd root; skip it.
            }
        }

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir.Trim(), "ffmpeg.exe")))
                    return Path.Combine(dir.Trim(), "ffmpeg.exe");
            }
            catch
            {
                // Skip malformed PATH entries.
            }
        }

        return null;
    }

    /// <summary>Runs the trim / export.
    ///
    /// A null <paramref name="scaleHeight"/> with
    /// <paramref name="frameAccurate"/> false is the lossless stream-copy tier
    /// - unless the output container cannot hold the source codec, in which
    /// case the clip is remuxed only as far as the container allows and the
    /// video is re-encoded. Otherwise the clip is re-encoded:
    /// <paramref name="codec"/> picks H.264 8-bit, HEVC Main 10 or AV1 Main 10,
    /// a positive <paramref name="scaleHeight"/> downsizes to that height first,
    /// and <paramref name="acceleration"/> chooses between the best hardware
    /// encoder on the machine and the software encoder.
    ///
    /// The container is taken from the output path's extension, which is what
    /// ffmpeg would infer anyway; it decides the audio codec and whether the
    /// video stream can be copied.
    ///
    /// The re-encode prefers a fully-GPU pipeline (hardware decode, GPU
    /// scaling, hardware encoder), which keeps the frames in VRAM: measured on
    /// the 4K test film that is 0.5 s of CPU for a 60 s clip against 53 s for
    /// software decode and CPU scaling, at the same wall time. Every candidate
    /// is proven with a short real encode before it is used, because a build
    /// can list an encoder whose GPU is absent, and a GPU scaler can refuse the
    /// encoder's frames (that is exactly what AMF does with 10-bit surfaces).
    /// The fallbacks are hardware decode + CPU scaling, then pure software.
    /// Progress is parsed from ffmpeg's own <c>time=</c> field.</summary>
    public static async Task ExportAsync(
        string input,
        string sourceCodec,
        int sourceWidth,
        int sourceHeight,
        double start,
        double end,
        string output,
        int? scaleHeight,
        ExportCodec codec = ExportCodec.H264,
        bool frameAccurate = false,
        bool isHdr = false,
        ExportAcceleration acceleration = ExportAcceleration.Gpu,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var ffmpeg = FindFfmpeg()
            ?? throw new InvalidOperationException(
                "ffmpeg.exe was not found. Install ffmpeg (https://ffmpeg.org/download.html) or place ffmpeg.exe next to the player to enable clip export.");

        if (end <= start)
            throw new InvalidOperationException("The clip end must be after its start.");

        var clipDuration = Math.Max(end - start, 0.001);
        var container = ExportFormats.FromPath(output);
        if (container == ExportFormat.Gif)
            throw new InvalidOperationException(
                "A GIF is written by the GIF exporter, which also sizes the file for sharing.");
        // Never write a codec the container cannot describe: the dialog already
        // restricts the choice, this is the second line of defence.
        codec = ExportFormats.Resolve(container, codec);
        var copyable = CanStreamCopy(input, container, sourceCodec);
        var reencode = scaleHeight is not null || frameAccurate || !copyable;
        if (!reencode && ExportFormats.NormalizeSourceCodec(sourceCodec).Length == 0)
        {
            // An unknown source codec cannot be proven remuxable, so re-encode
            // rather than hand ffmpeg a copy it may refuse.
            reencode = true;
        }

        Pipeline? pipeline = null;
        int? targetWidth = null;
        int? targetHeight = null;
        if (reencode)
        {
            // Frame-accurate at Original keeps the source size; a downscale tier
            // targets its own height. Width follows the source aspect ratio and
            // is forced even, because the GPU scalers take explicit sizes and
            // most encoders reject odd dimensions.
            targetHeight = scaleHeight is int requested ? requested : Math.Max(2, sourceHeight);
            targetWidth = EvenWidth(sourceWidth, sourceHeight, targetHeight.Value);
            // Proving a pipeline means real encodes, which can block for
            // seconds on a machine without that GPU. Never on the UI thread.
            pipeline = await Task.Run(
                () => PickPipeline(ffmpeg, input, codec, targetWidth.Value, targetHeight.Value, start, isHdr, acceleration),
                ct);
            AppLog.Write(
                $"trim export: container={container} encoder-mode={acceleration} codec={codec} " +
                $"target={targetWidth}x{targetHeight} pipeline={pipeline.Family} encoder={pipeline.Encoder}");
        }

        // AMF writes a fixed 27:20 sample aspect ratio into the bitstream
        // unless it is told the display aspect explicitly, which stretches the
        // clip (a 1920x1080 encode plays back as 2.4:1) and pads heights that
        // are not a multiple of 16 (1080 becomes 1082). Every re-encode gets
        // -aspect from the requested frame size, so the container and the
        // bitstream agree and no player has to guess.
        var aspect = targetWidth is int w && targetHeight is int h
            ? AspectRatio(w, h)
            : null;

        // A long clip on a slow CPU encoder can legitimately take a while, so
        // the bound is generous; cancellation is the real stop.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(60));
        var token = timeout.Token;

        List<string> BuildArguments(Pipeline? candidate)
        {
            var args = new List<string> { "-nostdin", "-y", "-hide_banner" };
            if (candidate is not null)
                args.AddRange(candidate.InputArgs);
            args.Add("-ss");
            args.Add(Fmt(start));
            args.Add("-t");
            args.Add(Fmt(end - start));
            args.Add("-i");
            args.Add(input);
            args.Add("-map");
            args.Add("0:v:0");
            args.Add("-map");
            args.Add("0:a:0?");

            if (candidate is null)
            {
                // Remux: the source video stream is copied untouched, and so is
                // the audio unless the container mandates its own codec.
                args.Add("-c:v");
                args.Add("copy");
                args.AddRange(ExportFormats.CopyAudioArgs(container));
            }
            else
            {
                var filter = candidate.Filter;
                if (candidate.ColorTags)
                    filter = string.IsNullOrEmpty(filter)
                        ? ColorFilter(isHdr)
                        : filter + "," + ColorFilter(isHdr);
                if (!string.IsNullOrEmpty(filter))
                {
                    args.Add("-vf");
                    args.Add(filter);
                }
                args.Add("-c:v");
                args.Add(candidate.Encoder);
                args.AddRange(candidate.EncoderArgs);
                if (aspect is not null)
                {
                    args.Add("-aspect");
                    args.Add(aspect);
                }
                // The container decides the audio codec: AAC everywhere it is
                // safe, Opus for WebM, MP3 for AVI.
                args.AddRange(ExportFormats.AudioArgs(container));
            }

            args.Add("-avoid_negative_ts");
            args.Add("make_zero");
            args.Add(output);
            return args;
        }

        async Task RunAsync(Pipeline? candidate, List<string> args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                throw new InvalidOperationException("ffmpeg could not be started.");
            HelperJob.Attach(proc);

            var log = new StringBuilder();
            try
            {
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync(token)) is not null)
                {
                    if (log.Length < 65536)
                        log.AppendLine(line);

                    var seconds = ParseProgressSeconds(line);
                    if (seconds is double value && progress is not null)
                        progress.Report(Math.Clamp(value / clipDuration, 0.0, 1.0));
                }

                await proc.WaitForExitAsync(token);
            }
            finally
            {
                // A cancelled export must stop the encoder, not just abandon its
                // stderr pipe. Without this, Cancel left ffmpeg writing the rest
                // of the clip to disk while the dialog said it had stopped.
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Already gone.
                }
            }

            if (proc.ExitCode != 0)
            {
                var tail = log.Length > 2000 ? log.ToString()[^2000..] : log.ToString();
                throw new InvalidOperationException(
                    $"{(candidate?.Family ?? "copy")} pipeline exited with code {proc.ExitCode}:\n{tail.Trim()}");
            }
        }

        await Task.Run(async () =>
        {
            var used = pipeline;
            try
            {
                await RunAsync(pipeline, BuildArguments(pipeline));
            }
            catch (Exception ex) when (pipeline is not null &&
                                       pipeline.Family != "software" &&
                                       ex is not OperationCanceledException)
            {
                // A hardware path can die part-way through - a decoder that
                // changes its surface format, a driver reset, a GPU that the
                // encoder probe could not predict. Never lose the export over
                // it: the software encoder produces the same clip, just slower.
                var retry = SoftwarePipeline(codec, targetWidth ?? 0, targetHeight ?? 0);
                used = retry;
                AppLog.Write(
                    $"trim export: {pipeline.Family}/{pipeline.Encoder} failed mid-encode, " +
                    $"retrying with {retry.Encoder} - {FirstLine(ex.Message)}");
                progress?.Report(0);
                await RunAsync(retry, BuildArguments(retry));
            }

            // Final size gate. Read the file that was actually written and
            // compare it with the request. A hardware encoder may round the frame
            // to its own alignment, which is why a tolerance exists per encoder
            // (AMF is within a couple of rows); anything beyond that tolerance is
            // a real mistake - a decoder that changed surface format, a scaler
            // that ignored the size - and is re-encoded once with the software
            // path, which honours the exact frame size.
            if (used is not null && targetWidth is int wantedW && targetHeight is int wantedH)
            {
                var produced = ReadVideoSize(ffmpeg, output);
                if (produced is { } written)
                {
                    AppLog.Write(
                        $"trim export: {used.Family}/{used.Encoder} wrote {written.Width}x{written.Height} " +
                        $"for a {wantedW}x{wantedH} request");
                }

                var tolerance = used.SizeTolerance;
                if (produced is { } size &&
                    (Math.Abs(size.Width - wantedW) > tolerance ||
                     Math.Abs(size.Height - wantedH) > tolerance))
                {
                    AppLog.Write(
                        $"trim export: {used.Family}/{used.Encoder} wrote {size.Width}x{size.Height} " +
                        $"for a {wantedW}x{wantedH} request - re-encoding at the exact size");
                    progress?.Report(0);
                    var exact = SoftwarePipeline(codec, wantedW, wantedH);
                    await RunAsync(exact, BuildArguments(exact));
                }
            }
        }, token);

        progress?.Report(1.0);
    }

    /// <summary>Extracts the clip's audio track as a plain MP3. No video is
    /// decoded or written, so this is quick even for a long clip; the source is
    /// still read from the clip window with an input seek, and mp3lame encodes
    /// the first audio stream at 192 kbps.</summary>
    public static async Task ExportAudioAsync(
        string input,
        double start,
        double end,
        string output,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var ffmpeg = FindFfmpeg()
            ?? throw new InvalidOperationException(
                "ffmpeg.exe was not found. Install ffmpeg or place ffmpeg.exe next to the player to export audio.");

        if (end <= start)
            throw new InvalidOperationException("The clip end must be after its start.");

        var clipDuration = Math.Max(end - start, 0.001);
        var args = new List<string>
        {
            "-nostdin", "-y", "-hide_banner",
            "-ss", Fmt(start),
            "-t", Fmt(end - start),
            "-i", input,
            // Optional map: a clip without audio fails with ffmpeg's own error
            // rather than writing a silent file, which is what the dialog reports.
            "-map", "0:a:0?",
            "-vn",
            "-c:a", "libmp3lame",
            "-b:a", "192k",
            "-id3v2_version", "3",
            "-avoid_negative_ts", "make_zero",
            output,
        };

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new InvalidOperationException("ffmpeg could not be started.");
        HelperJob.Attach(proc);

        var log = new StringBuilder();
        try
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync(ct)) is not null)
            {
                if (log.Length < 65536)
                    log.AppendLine(line);

                var seconds = ParseProgressSeconds(line);
                if (seconds is double value && progress is not null)
                    progress.Report(Math.Clamp(value / clipDuration, 0.0, 1.0));
            }

            await proc.WaitForExitAsync(ct);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone.
            }
        }

        if (proc.ExitCode != 0)
        {
            var tail = log.Length > 2000 ? log.ToString()[^2000..] : log.ToString();
            throw new InvalidOperationException(
                $"ffmpeg exited with code {proc.ExitCode}:\n{tail.Trim()}");
        }

        if (!File.Exists(output) || new FileInfo(output).Length == 0)
            throw new InvalidOperationException("ffmpeg wrote no audio - the clip may have no audio track.");

        AppLog.Write($"audio export: {Path.GetFileName(input)} [{Fmt(start)}..{Fmt(end)}] -> {Path.GetFileName(output)}");
        progress?.Report(1.0);
    }

    /// <summary>How many encodes a GIF export may spend looking for a size that
    /// fits: the first one is measured, the next is predicted from it, the
    /// third is the safety net.</summary>
    private const int MaxGifAttempts = 3;

    /// <summary>The GIF that was actually written: its real frame width and
    /// height, the frame rate it settled on, and its size on disk.</summary>
    public sealed record GifExportResult(int Width, int Height, double Fps, long Bytes);

    /// <summary>Writes the clip as an animated GIF sized to be shared as-is.
    ///
    /// A shareable GIF is not a video encode: it is a 256-colour palette, no
    /// audio, a loop, and - the part that decides everything else - a file size
    /// under the upload limit. The ceiling is 10 MB
    /// (<see cref="ExportFormats.GifMaxBytes"/>): the strictest per-file limit
    /// free accounts publish for images and GIFs, and inside every paid tier,
    /// so the file uploads without being re-encoded by the host.
    ///
    /// The frame rate starts at 20 fps and may drop to 12.5 then 10, and the
    /// width steps 640 → 480 → 400 → 360 → 320 → 256 - but only when a written
    /// file proves it is needed. The first encode is measured, and the width
    /// for the next attempt is derived from how far over the ceiling it came
    /// (bytes scale roughly with pixel count), so a clip normally settles in
    /// one retry instead of walking the whole ladder.
    ///
    /// Those frame rates are the ones a GIF can actually store: a GIF frame
    /// delay is whole centiseconds, so 20 fps is 5 cs, 12.5 fps is 8 cs and
    /// 10 fps is 10 cs, while a nominal 15 fps is written as 7 cs and plays 5%
    /// slow.
    ///
    /// The GIF is written to a sibling temporary file and moved into place only
    /// once it fits, so a cancelled or oversized export never leaves a
    /// half-written file under the user's name.</summary>
    public static async Task<GifExportResult> ExportGifAsync(
        string input,
        double start,
        double end,
        string output,
        int requestedWidth = ExportFormats.DefaultGifWidth,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var ffmpeg = FindFfmpeg()
            ?? throw new InvalidOperationException(
                "ffmpeg.exe was not found. Install ffmpeg or place ffmpeg.exe next to the player to export a GIF.");

        if (end <= start)
            throw new InvalidOperationException("The clip end must be after its start.");

        var clipDuration = Math.Max(end - start, 0.001);
        var width = Math.Clamp(
            requestedWidth > 0 ? requestedWidth : ExportFormats.DefaultGifWidth, 160, 640);

        // Best first: the requested width at 20 fps, then slower, then narrower.
        var ladder = new List<(int Width, double Fps)>();
        foreach (var candidateWidth in new[] { 640, 480, 400, 360, 320, 256 })
        {
            if (candidateWidth > width)
                continue;
            foreach (var fps in new[] { 20.0, 12.5, 10.0 })
                ladder.Add((candidateWidth, fps));
        }
        if (ladder.Count == 0)
            ladder.Add((width, 20.0));

        var temp = output + ".part.gif";
        var attempts = 0;
        var index = 0;
        var last = ladder[0];
        long lastBytes = 0;
        try
        {
            while (index < ladder.Count)
            {
                last = ladder[index];
                lastBytes = await EncodeGifAsync(
                    ffmpeg, input, start, clipDuration, temp, last.Width, last.Fps, progress, ct);
                attempts++;
                AppLog.Write(
                    $"gif export: {last.Width}px {last.Fps:0.#}fps wrote {lastBytes / 1_000_000.0:0.00} MB " +
                    $"(limit {ExportFormats.GifMaxBytes / 1_000_000.0:0} MB)");

                if (lastBytes <= ExportFormats.GifMaxBytes || attempts >= MaxGifAttempts)
                    break;

                // Bytes scale roughly with pixel count at a fixed duration, so
                // solve for the width that would have fitted and keep 10%
                // headroom; every ladder entry still wider than that would only
                // fail again.
                var scale = Math.Sqrt(
                    (double)ExportFormats.GifMaxBytes / lastBytes) * 0.9;
                var predictedWidth = (int)(last.Width * scale);
                var next = index + 1;
                while (next < ladder.Count && ladder[next].Width > predictedWidth)
                    next++;
                index = Math.Max(next, index + 1);
                progress?.Report(0);
            }

            if (lastBytes > ExportFormats.GifMaxBytes)
            {
                throw new InvalidOperationException(
                    $"The clip is too long for a 10 MB GIF: even {last.Width} px at " +
                    $"{last.Fps:0.#} fps wrote {lastBytes / 1_000_000.0:0.0} MB. Trim a shorter range, " +
                    "or export it as a video clip instead.");
            }

            File.Move(temp, output, overwrite: true);
            var written = ReadVideoSize(ffmpeg, output);
            var height = written?.Height ?? 0;
            progress?.Report(1.0);
            AppLog.Write(
                $"gif export: {Path.GetFileName(input)} [{Fmt(start)}..{Fmt(end)}] -> " +
                $"{Path.GetFileName(output)} {last.Width}x{(height > 0 ? height.ToString() : "?")} " +
                $"{last.Fps:0.#} fps {lastBytes / 1_000_000.0:0.00} MB in {attempts} attempt(s)");
            return new GifExportResult(last.Width, height, last.Fps, lastBytes);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // A leftover .part.gif is not worth failing an export over.
            }
        }
    }

    /// <summary>One GIF encode at a fixed width and frame rate, into
    /// <paramref name="temp"/>. A single filter graph does the palette work:
    /// the frame rate and scale come first (so the palette pass sees exactly
    /// the frames that are written), then the stream is split into a palette
    /// generator and the GIF encoder, which is one decode pass over the source
    /// instead of two. Returns the file's size in bytes.</summary>
    private static async Task<long> EncodeGifAsync(
        string ffmpeg,
        string input,
        double start,
        double clipDuration,
        string temp,
        int width,
        double fps,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var graph =
            "fps=" + fps.ToString("0.###", CultureInfo.InvariantCulture) +
            $",scale={width}:-2:flags=lanczos," +
            "split[a][b];[a]palettegen=max_colors=256:stats_mode=diff[p];" +
            "[b][p]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle";

        var args = new List<string>
        {
            "-nostdin", "-y", "-hide_banner",
            "-ss", Fmt(start),
            "-t", Fmt(clipDuration),
            "-i", input,
            "-map", "0:v:0",
            "-vf", graph,
            // No audio, subtitle or data stream: a GIF holds one image stream.
            "-an", "-sn", "-dn",
            // 0 = loop forever, which is what a chat GIF is for.
            "-loop", "0",
            temp,
        };

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var token = timeout.Token;

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new InvalidOperationException("ffmpeg could not be started.");
        HelperJob.Attach(proc);

        var log = new StringBuilder();
        try
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync(token)) is not null)
            {
                if (log.Length < 65536)
                    log.AppendLine(line);

                var seconds = ParseProgressSeconds(line);
                if (seconds is double value && progress is not null)
                {
                    // Cap below 1: the export is not finished until the file
                    // has been checked against the size ceiling.
                    progress.Report(Math.Clamp(value / clipDuration * 0.9, 0.0, 0.9));
                }
            }

            await proc.WaitForExitAsync(token);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone.
            }
        }

        if (proc.ExitCode != 0)
        {
            var tail = log.Length > 2000 ? log.ToString()[^2000..] : log.ToString();
            throw new InvalidOperationException(
                $"the GIF encoder exited with code {proc.ExitCode}:\n{tail.Trim()}");
        }

        if (!File.Exists(temp) || new FileInfo(temp).Length == 0)
            throw new InvalidOperationException("ffmpeg wrote no GIF - the clip may have no video stream.");

        return new FileInfo(temp).Length;
    }

    private static string FirstLine(string text)
    {
        var index = text.IndexOf('\n');
        return (index < 0 ? text : text[..index]).Trim();
    }

    /// <summary>The always-available software pipeline for a codec and size,
    /// used both as the last probe candidate and as the mid-export retry.</summary>
    private static Pipeline SoftwarePipeline(ExportCodec codec, int width, int height)
    {
        var (encoder, encoderArgs) = codec switch
        {
            ExportCodec.H264 => ("libx264", new[] { "-crf", "18", "-preset", "fast", "-pix_fmt", "yuv420p" }),
            ExportCodec.Hevc10 => ("libx265", new[] { "-crf", "20", "-preset", "medium", "-pix_fmt", "yuv420p10le" }),
            _ => ("libsvtav1", new[] { "-crf", "30", "-preset", "6", "-pix_fmt", "yuv420p10le" }),
        };
        // A zero size only happens if the export was asked to keep the source
        // size and the probe was never needed; scale=-2 keeps the aspect then.
        var filter = width > 0 && height > 0
            ? $"scale={width}:{height}:flags=lanczos"
            : "scale=-2:trunc(ih/2)*2";
        return new Pipeline("software", Array.Empty<string>(), filter, encoder, encoderArgs);
    }

    /// <summary>Reduced display aspect ratio for a frame size, e.g. 1920x1080
    /// becomes <c>16:9</c>. Passed to the encoder as <c>-aspect</c>, without
    /// which AMF stamps every clip with a 27:20 sample aspect ratio.</summary>
    private static string AspectRatio(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return "16:9";
        var a = width;
        var b = height;
        while (b != 0)
            (a, b) = (b, a % b);
        return $"{width / a}:{height / a}";
    }

    /// <summary>Width that matches the source aspect ratio at
    /// <paramref name="height"/>, rounded to an even number of pixels.</summary>
    private static int EvenWidth(int sourceWidth, int sourceHeight, int height)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            return Math.Max(2, height * 16 / 9 / 2 * 2);
        var width = (int)Math.Round(sourceWidth * (double)height / sourceHeight);
        return Math.Max(2, width / 2 * 2);
    }

    /// <summary>One concrete ffmpeg configuration: the options that go before
    /// <c>-i</c> (hardware device selection), the optional video filter, and
    /// the encoder with its quality flags.</summary>
    private sealed record Pipeline(
        string Family,
        string[] InputArgs,
        string Filter,
        string Encoder,
        string[] EncoderArgs)
    {
        /// <summary>Explicit colour tagging is only safe once the frame is in
        /// CPU memory. On a GPU surface the tag counts as a format conversion,
        /// which scale_d3d12 refuses ("Function not implemented") and the whole
        /// export dies mid-encode even though a short probe passed. The
        /// zero-copy paths inherit the source's own colour description anyway.</summary>
        public bool ColorTags =>
            Family is "cpu-nvenc" or "cpu-amf" or "cpu-qsv" or "software";

        /// <summary>av1_amf rounds the frame up to its own block alignment
        /// (1920x1080 comes back as 1920x1082, 2592x1080 as 2624x1082) and no
        /// flag stops it. The clip is still AV1 Main 10 and -aspect records the
        /// requested shape, so the picture plays at exactly the intended aspect
        /// ratio; only the pixel count differs, by well under one percent. That
        /// is the trade for using the fixed-function encoder at all, so the probe
        /// and the final size gate accept a difference within this many pixels
        /// for that one encoder instead of rejecting the fast path. </summary>
        public int SizeTolerance =>
            Encoder == "av1_amf" ? 64 : 0;
    }

    /// <summary>Pipelines that already failed a probe in this session, keyed by
    /// family + codec, so the second export does not pay for them again.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _pipelineFailed =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Pipeline> _pipelineCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the export dialog shows about GPU encoding. <c>Label</c>
    /// names the vendor encoder that answered when one did; <c>Reason</c>
    /// carries the driver errors when none did.</summary>
    public sealed record GpuSupport(bool Available, string Label, string Reason);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ExportCodec, Task<GpuSupport>> _gpuProbes =
        new();

    /// <summary>Detects, for a codec, whether this machine has a hardware
    /// encoder and which one it is. Each vendor encoder is asked to produce a
    /// single frame: the encoder list says what the build ships, not what the
    /// GPU can do, so only a real encode distinguishes NVENC from the AMD card
    /// that has to answer instead. Results (success or failure) are cached for
    /// the process; the probe costs a few milliseconds once the driver has
    /// refused.</summary>
    public static Task<GpuSupport> DetectGpuAsync(ExportCodec codec, CancellationToken ct = default)
        => _gpuProbes.GetOrAdd(codec, c => Task.Run(() => DetectGpu(c), CancellationToken.None));

    private static readonly Regex LogPrefixRegex =
        new(@"^\[[^\]]*@\s*[^\]]+\]\s*", RegexOptions.Compiled);

    private static GpuSupport DetectGpu(ExportCodec codec)
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
            return new GpuSupport(false, string.Empty,
                "ffmpeg was not found, so the hardware encoders could not be checked.");

        var fatal = new List<string>();
        foreach (var (family, encoder) in GpuCandidates(codec))
        {
            var args = new List<string>
            {
                "-nostdin", "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=256x256:d=0.1",
                "-frames:v", "1",
                "-pix_fmt", codec == ExportCodec.H264 ? "nv12" : "p010le",
                "-c:v", encoder,
                "-f", "null", "-",
            };

            var run = RunCapture(ffmpeg, args, 8_000);
            if (run.Ok)
            {
                AppLog.Write($"gpu detect: {codec} -> {family}/{encoder}");
                return new GpuSupport(true, $"{family} ({encoder})", string.Empty);
            }

            fatal.Add($"{family}: {ProbeReason(run.Log)}");
        }

        var reason = "No hardware " + ExportFormats.CodecName(codec) + " encoder answered - " +
                     string.Join("; ", fatal) + ".";
        AppLog.Write("gpu detect: " + reason);
        return new GpuSupport(false, string.Empty, reason);
    }

    /// <summary>Hardware encoder candidates for a codec, most preferred first:
    /// the same vendor order the export pipelines use.</summary>
    private static IEnumerable<(string Family, string Encoder)> GpuCandidates(ExportCodec codec) => codec switch
    {
        ExportCodec.H264 => new[] { ("NVIDIA NVENC", "h264_nvenc"), ("Intel Quick Sync", "h264_qsv"), ("AMD AMF", "h264_amf") },
        ExportCodec.Hevc10 => new[] { ("NVIDIA NVENC", "hevc_nvenc"), ("Intel Quick Sync", "hevc_qsv"), ("AMD AMF", "hevc_amf") },
        _ => new[] { ("NVIDIA NVENC", "av1_nvenc"), ("Intel Quick Sync", "av1_qsv"), ("AMD AMF", "av1_amf") },
    };

    /// <summary>The sentence from a failed probe that actually explains it, e.g.
    /// <c>Cannot load nvcuda.dll</c> for a missing NVIDIA driver.</summary>
    private static string ProbeReason(string log)
    {
        foreach (var raw in log.Split('\n'))
        {
            var line = LogPrefixRegex.Replace(raw.Trim(), string.Empty);
            if (line.Length == 0)
                continue;
            if (line.Contains("Cannot", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Unable", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("No device", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Unknown", StringComparison.OrdinalIgnoreCase))
                return line;
        }

        var last = log.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim()
                   ?? string.Empty;
        return last.Length == 0 ? "the encoder did not start" : LogPrefixRegex.Replace(last, string.Empty);
    }

    /// <summary>Every candidate for a codec and target size, best first:
    /// vendor zero-copy (NVENC / QSV / D3D12 / AMF), then hardware decode with
    /// CPU scaling and the same encoders, then software. A CPU export skips the
    /// hardware candidates entirely, so it never probes or touches the GPU.</summary>
    private static IEnumerable<Pipeline> Pipelines(ExportCodec codec, int width, int height, ExportAcceleration acceleration)
    {
        if (acceleration == ExportAcceleration.Cpu)
        {
            yield return SoftwarePipeline(codec, width, height);
            yield break;
        }

        var tenBit = codec != ExportCodec.H264;
        var surface = tenBit ? "p010le" : "nv12";
        var size = $"w={width}:h={height}";
        var qp = codec == ExportCodec.Av1_10 ? 26 : 20;

        var (nvenc, qsv, d3d12) = codec switch
        {
            ExportCodec.H264 => ("h264_nvenc", "h264_qsv", "h264_d3d12va"),
            ExportCodec.Hevc10 => ("hevc_nvenc", "hevc_qsv", "hevc_d3d12va"),
            _ => ("av1_nvenc", "av1_qsv", "av1_d3d12va"),
        };

        // AMF is reached with the frame already downloaded (the zero-copy
        // vpp_amf path cannot emit p010 surfaces and the d3d11 sampler refuses
        // them), which keeps all three codecs on the fixed-function encoder
        // instead of libx264/libx265/libsvtav1. It is several times faster than
        // software AV1 on the same clip; the only cost is that it rounds the
        // frame (see Pipeline.SizeTolerance) and needs -aspect to describe the
        // picture correctly (see AspectRatio).
        var amf = codec switch
        {
            ExportCodec.H264 => "h264_amf",
            ExportCodec.Hevc10 => "hevc_amf",
            _ => "av1_amf",
        };

        // NVIDIA: CUDA decode, scale_cuda, NVENC - all in VRAM.
        yield return new Pipeline("nvenc",
            new[] { "-hwaccel", "cuda", "-hwaccel_output_format", "cuda" },
            $"scale_cuda={size}:format={surface}", nvenc,
            new[] { "-rc", "constqp", "-qp", qp.ToString(CultureInfo.InvariantCulture), "-pix_fmt", surface });

        // Intel Quick Sync.
        yield return new Pipeline("qsv",
            new[] { "-hwaccel", "qsv", "-hwaccel_output_format", "qsv" },
            $"scale_qsv={size}:format={surface}", qsv,
            new[] { "-global_quality", (qp + 2).ToString(CultureInfo.InvariantCulture), "-pix_fmt", surface });

        // Direct3D12: vendor-neutral on Windows 10/11. scale_d3d12 cannot
        // convert the pixel format ("Function not implemented"), so the surface
        // keeps whatever the decoder produced; -pix_fmt only takes effect when
        // the decoder already gave a matching surface. That makes this the
        // zero-copy path for a 10-bit source and an 8-bit-only one for an 8-bit
        // source - which is exactly why the probe verifies the emitted format
        // instead of trusting the exit code. It sits after AMF because the
        // D3D12 decoder can change surface format mid-stream and abort the
        // filter; the export retries on the software encoder if that happens.
        // Note there is no vpp_amf zero-copy candidate: it cannot emit p010
        // surfaces ("Function not implemented") and dies part-way through a
        // real export after passing a short probe, so AMF is only reached with
        // the frame already downloaded.
        yield return new Pipeline("d3d12va",
            new[] { "-hwaccel", "d3d12va", "-hwaccel_output_format", "d3d12" },
            $"scale_d3d12={size}", d3d12,
            new[] { "-qp", qp.ToString(CultureInfo.InvariantCulture), "-pix_fmt", surface });

        // Hardware decode (frame downloaded), CPU Lanczos scale, hardware
        // encoder - still far cheaper than software decoding a 4K stream, and
        // the only way to reach a 10-bit AMF/NVENC/QSV encoder on a machine
        // whose GPU scaler cannot change the surface format.
        yield return new Pipeline("cpu-nvenc",
            new[] { "-hwaccel", "d3d11va" },
            $"scale={width}:{height}:flags=lanczos", nvenc,
            new[] { "-rc", "constqp", "-qp", qp.ToString(CultureInfo.InvariantCulture), "-pix_fmt", surface });
        if (amf is not null)
        {
            yield return new Pipeline("cpu-amf",
                new[] { "-hwaccel", "d3d11va" },
                $"scale={width}:{height}:flags=lanczos", amf,
                new[] { "-rc", "cqp", "-qp_i", qp.ToString(CultureInfo.InvariantCulture),
                        "-qp_p", qp.ToString(CultureInfo.InvariantCulture), "-pix_fmt", surface });
        }
        yield return new Pipeline("cpu-qsv",
            new[] { "-hwaccel", "d3d11va" },
            $"scale={width}:{height}:flags=lanczos", qsv,
            new[] { "-global_quality", (qp + 2).ToString(CultureInfo.InvariantCulture), "-pix_fmt", surface });

        // Software, always available.
        yield return SoftwarePipeline(codec, width, height);
    }

    /// <summary>The colour description tagged onto the frames themselves. It
    /// has to go through <c>setparams</c> rather than the global
    /// <c>-color_primaries/-color_trc/-colorspace</c> output options: the AMF
    /// encoder ignores those and writes BT.2020/PQ into the VUI of every Main 10
    /// clip, so an SDR export would read as HDR and be tone-mapped wrongly by
    /// every player. The bitstream filters cannot help either - hevc_metadata
    /// cannot parse AMF's own extradata.</summary>
    private static string ColorFilter(bool isHdr) => isHdr
        ? "setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc"
        : "setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709";

    /// <summary>Picks the first pipeline that completes a real 0.4 s encode of
    /// the actual file *and* emits the requested size and pixel format. The
    /// software pipeline is returned unconditionally if every hardware
    /// candidate fails, since libx264/libx265/libsvtav1 are compiled in.</summary>
    private static Pipeline PickPipeline(
        string ffmpeg,
        string input,
        ExportCodec codec,
        int width,
        int height,
        double start,
        bool isHdr,
        ExportAcceleration acceleration)
    {
        // The user asked for pixel-exact software encoding; the probe exists to
        // pick between hardware encoders, so there is nothing to negotiate.
        if (acceleration == ExportAcceleration.Cpu)
            return SoftwarePipeline(codec, width, height);

        var key = $"{input}|{codec}|{width}x{height}";
        if (_pipelineCache.TryGetValue(key, out var cached))
            return cached;

        // A 10-bit codec must actually come out 10-bit: several encoders accept
        // p010le and silently emit 8-bit, and at least one (av1_amf) pads the
        // frame height. The probe writes a real file and reads it back, so both
        // are caught instead of shipping a wrong clip.
        var tenBit = codec != ExportCodec.H264;
        var aspect = AspectRatio(width, height);

        Pipeline? software = null;
        foreach (var candidate in Pipelines(codec, width, height, acceleration))
        {
            if (candidate.Family == "software")
            {
                software = candidate;
                break;
            }

            var familyKey = candidate.Family + "|" + codec;
            if (_pipelineFailed.ContainsKey(familyKey))
                continue;

            if (ProbePipeline(ffmpeg, input, candidate, start, width, height, aspect, tenBit, isHdr))
            {
                _pipelineCache[key] = candidate;
                return candidate;
            }

            _pipelineFailed[familyKey] = true;
            AppLog.Write($"trim export: probe rejected {candidate.Family}/{candidate.Encoder} for {codec} at {width}x{height}");
        }

        var fallback = software ?? throw new InvalidOperationException(
            "No usable video encoder was found for the selected codec.");
        _pipelineCache[key] = fallback;
        return fallback;
    }

    /// <summary>Matches the video description ffmpeg prints for a stream, e.g.
    /// <c>Video: hevc (Main 10), p010le(tv, progressive), 1920x1080</c> and
    /// captures the pixel format and the frame size. The last match in an
    /// encode log is the output stream, which is the one that matters.</summary>
    private static readonly Regex StreamVideoRegex = new(
        @"Video:\s*[^,]+,\s*([a-z0-9_]+)(?:\([^)]*\))?[^,]*,\s*(\d+)x(\d+)",
        RegexOptions.Compiled);

    /// <summary>Runs a short real encode with the candidate on the file that is
    /// about to be exported, so a decoder/encoder pair that cannot negotiate
    /// surfaces is caught here instead of mid-export - and so an encoder that
    /// quietly changes the frame size or drops to 8-bit is rejected rather than
    /// shipped.</summary>
    private static bool ProbePipeline(
        string ffmpeg,
        string input,
        Pipeline pipeline,
        double start,
        int wantedWidth,
        int wantedHeight,
        string aspect,
        bool tenBit,
        bool isHdr)
    {
        // The probe muxes to a real container rather than -f null. Encoders can
        // report the requested frame size while the muxer writes something else
        // (av1_amf turned 1920x1080 into 1920x1082 and compensated with a sample
        // aspect ratio), so only the file itself is trustworthy.
        var probeFile = Path.Combine(
            Path.GetTempPath(), $"savitar-probe-{Guid.NewGuid():N}.mkv");
        try
        {
            var encode = new List<string>
            {
                "-nostdin", "-y", "-hide_banner", "-loglevel", "error",
            };
            encode.AddRange(pipeline.InputArgs);
            encode.AddRange(new[]
            {
                "-ss", Fmt(Math.Max(0.0, start)), "-t", "0.4", "-i", input,
                "-map", "0:v:0",
            });
            var probeFilter = pipeline.Filter;
            if (pipeline.ColorTags)
                probeFilter = string.IsNullOrEmpty(probeFilter)
                    ? ColorFilter(isHdr)
                    : probeFilter + "," + ColorFilter(isHdr);
            if (!string.IsNullOrEmpty(probeFilter))
            {
                encode.Add("-vf");
                encode.Add(probeFilter);
            }
            encode.Add("-c:v");
            encode.Add(pipeline.Encoder);
            encode.AddRange(pipeline.EncoderArgs);
            encode.Add("-aspect");
            encode.Add(aspect);
            // The probe must see exactly the real argument list: a colour filter
            // that a GPU scaler refuses is what turned a passing d3d12 probe into
            // a mid-export "Function not implemented".
            encode.AddRange(new[] { "-an", "-f", "matroska", probeFile });

            if (!RunCapture(ffmpeg, encode, 15_000).Ok)
                return false;

            // Read the file back: this is what a player will actually see.
            var read = RunCapture(ffmpeg, new[]
            {
                "-nostdin", "-hide_banner", "-i", probeFile,
            }, 15_000);
            var matches = StreamVideoRegex.Matches(read.Log);
            if (matches.Count == 0)
                return false;

            // The last match is the video stream of the file just written. A
            // container spells the format yuv420p10le where the encoder said
            // p010le, so the test is on depth rather than on one name.
            var produced = matches[^1];
            var producedWidth = int.Parse(produced.Groups[2].Value, CultureInfo.InvariantCulture);
            var producedHeight = int.Parse(produced.Groups[3].Value, CultureInfo.InvariantCulture);
            if (Math.Abs(producedWidth - wantedWidth) > pipeline.SizeTolerance)
                return false;
            if (Math.Abs(producedHeight - wantedHeight) > pipeline.SizeTolerance)
                return false;
            return IsTenBitFormat(produced.Groups[1].Value) == tenBit;
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probeFile))
                    File.Delete(probeFile);
            }
            catch
            {
                // A leftover temp file is not worth failing an export over.
            }
        }
    }

    /// <summary>The frame size of the clip at <paramref name="path"/>, read from
    /// the last video stream ffmpeg describes. Null when the file is missing or
    /// carries no video stream.</summary>
    private static (int Width, int Height)? ReadVideoSize(string ffmpeg, string path)
    {
        if (!File.Exists(path))
            return null;

        var read = RunCapture(ffmpeg, new[]
        {
            "-nostdin", "-hide_banner", "-i", path,
        }, 15_000);

        var matches = StreamVideoRegex.Matches(read.Log);
        if (matches.Count == 0)
            return null;

        var match = matches[^1];
        return int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) &&
               int.TryParse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height)
            ? (width, height)
            : null;
    }

    /// <summary>Runs ffmpeg to completion, keeping the tail of stderr for
    /// diagnosis. Used by the probe, which needs the stream description.</summary>
    private static (bool Ok, string Log) RunCapture(
        string ffmpeg, IEnumerable<string> args, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            return (false, string.Empty);
        HelperJob.Attach(proc);

        var log = new StringBuilder();
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is { Length: > 0 } line && log.Length < 65536)
                log.AppendLine(line);
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(); } catch { /* already gone */ }
            return (false, log.ToString());
        }

        // WaitForExit(n) does not drain the async readers; this overload does.
        proc.WaitForExit();
        return (proc.ExitCode == 0, log.ToString());
    }

    /// <summary>Whether a pixel-format name carries more than 8 bits per
    /// component. The encoders in play emit one of these; everything else
    /// (nv12, yuv420p, ...) is 8-bit.</summary>
    private static bool IsTenBitFormat(string format)
        => format.ToLowerInvariant() is
            "p010le" or "p010be" or "p012le" or "p016le" or "p210le" or "p410le" or
            "yuv420p10le" or "yuv420p10be" or "yuv422p10le" or "yuv444p10le" or
            "yuv420p12le" or "nv20le" or "xv30le";

    private static double? ParseProgressSeconds(string line)
    {
        var m = OutTimeMsRegex.Match(line);
        if (m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
            return ms / 1000.0;

        m = TimeRegex.Match(line);
        if (!m.Success)
            return null;
        if (!int.TryParse(m.Groups[1].Value, out var h) || !int.TryParse(m.Groups[2].Value, out var min))
            return null;
        if (!double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
            return null;
        return h * 3600.0 + min * 60.0 + s;
    }

    private static string Fmt(double value)
        => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Builds the timeline's peak profile.
    ///
    /// A short file is decoded in full: one second of work and every bucket is
    /// exact. A feature film cannot be done that way. Its audio is interleaved
    /// with the video, so a full pass physically reads the whole file - 23 GB
    /// and about two minutes on a hard disk for a 4K film - which is why the
    /// timeline sat empty until long after the file was open. Long files are
    /// sampled instead: a short window is decoded every few seconds of runtime
    /// with an input seek, so each sample reads tens of kilobytes rather than
    /// the whole film, and the profile is interpolated between the samples.
    ///
    /// <paramref name="progress"/> receives a normalized snapshot as samples
    /// complete, so the bars draw left to right instead of appearing only once
    /// the whole pass is done.</summary>
    public static Task<double[]> GeneratePeaksAsync(
        string path,
        double durationSeconds,
        IProgress<double[]>? progress = null,
        CancellationToken ct = default)
    {
        var ffmpeg = FindFfmpeg()
            ?? throw new InvalidOperationException(
                "ffmpeg.exe was not found. Install ffmpeg or place ffmpeg.exe next to the player to see the audio waveform.");

        if (durationSeconds is > 0 and < FullDecodeLimitSeconds)
            return Task.Run(() => GenerateFullPeaks(ffmpeg, path, durationSeconds, ct), ct);

        return GenerateSampledPeaksAsync(ffmpeg, path, durationSeconds, progress, ct);
    }

    /// <summary>Files shorter than this are decoded in full; a full pass on a
    /// two-minute clip costs about a second, and exact beats interpolated.</summary>
    private const double FullDecodeLimitSeconds = 150;

    /// <summary>Upper bound on sampled windows. One window per ~30 s of
    /// runtime, so a 197-minute film uses ~90 rather than 160: the profile is
    /// interpolated anyway, and every extra window is another seek into a
    /// multi-gigabyte file competing with playback for the disk.</summary>
    private const int MaxWaveformWindows = 96;

    /// <summary>Three short decodes at a time. The pass only runs when Trim
    /// Mode is opened (never during normal playback), so the wall-clock win is
    /// worth more than a perfectly quiet disk; each ffmpeg is pinned to one
    /// thread so the total is still small.</summary>
    private const int WaveformWindowParallelism = 3;

    /// <summary>
    /// Lowers the priority of a waveform decoder so it yields to playback. The
    /// pass reads the same disk mpv is reading from, and until now it did so at
    /// normal priority while the hover badge's decoder was already below it: the
    /// tester's capture has the 4-5 s sweep sitting next to seek slowness and
    /// drop bursts (2026-11-27). Never fatal - a process that exited between
    /// Start and here, or one the OS refuses, still decodes.
    /// </summary>
    private static void LowerPriority(Process proc)
    {
        try
        {
            proc.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // Already gone, or protected; the decode still works.
        }
    }

    /// <summary>Decodes one short window with an input seek and returns its
    /// absolute peak. Only that window's audio is read, which is the whole
    /// point of sampling: a feature film's audio is spread through its video,
    /// so reading a full track means reading the file.</summary>
    private static double DecodeWindowPeak(
        string ffmpeg,
        string path,
        double startSeconds,
        double lengthSeconds,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        // Input seeking, before -i: a container seek that skips the intervening
        // packets instead of decoding and discarding them.
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(Fmt(Math.Max(0.0, startSeconds)));
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add(Fmt(Math.Max(0.1, lengthSeconds)));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(path);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0?");
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(WaveformSampleRate.ToString(CultureInfo.InvariantCulture));
        // One decode thread: the waveform is background work and must never
        // take cores away from mpv while a film is playing.
        psi.ArgumentList.Add("-threads");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("s16le");
        psi.ArgumentList.Add("-");

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            return 0;
        HelperJob.Attach(proc);
        LowerPriority(proc);

        _ = proc.StandardError.ReadToEndAsync();
        var peak = 0;
        var buffer = new byte[16384];
        var lowByte = (byte)0;
        var haveLow = false;
        try
        {
            int read;
            while ((read = proc.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                for (var i = 0; i < read; i++)
                {
                    if (!haveLow)
                    {
                        lowByte = buffer[i];
                        haveLow = true;
                        continue;
                    }

                    // s16le: low byte first, then high byte.
                    var v = (short)((buffer[i] << 8) | lowByte);
                    var abs = v < 0 ? -v : v;
                    if (abs > peak)
                        peak = abs;
                    haveLow = false;
                }
            }

            proc.WaitForExit(15_000);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill();
            }
            catch
            {
                // Best effort.
            }
        }

        return peak;
    }

    private static async Task<double[]> GenerateSampledPeaksAsync(
        string ffmpeg,
        string path,
        double durationSeconds,
        IProgress<double[]>? progress,
        CancellationToken ct)
    {
        var buckets = WaveformBucketCount;
        var duration = Math.Max(durationSeconds, 1.0);

        // One window per ~15 s of runtime, capped so a very long film still
        // costs a bounded number of seeks.
        var windows = Math.Clamp((int)Math.Ceiling(duration / 30.0), 24, MaxWaveformWindows);
        var slot = duration / windows;
        var windowLength = Math.Clamp(slot * 0.5, 0.5, 4.0);

        var windowPeaks = new double[windows];
        var windowDone = new bool[windows];
        var gate = new object();
        var completed = 0;
        var worstWindowMs = 0.0;
        var sw = Stopwatch.StartNew();

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = WaveformWindowParallelism,
            CancellationToken = ct,
        };

        await Parallel.ForEachAsync(Enumerable.Range(0, windows), options, (i, token) =>
        {
            var centre = (i + 0.5) * slot;
            var start = Math.Max(0.0, centre - windowLength * 0.5);
            var windowWatch = Stopwatch.StartNew();
            var peak = DecodeWindowPeak(ffmpeg, path, start, windowLength, token);
            windowWatch.Stop();

            double[]? snapshot = null;
            lock (gate)
            {
                windowPeaks[i] = peak;
                windowDone[i] = true;
                completed++;
                if (windowWatch.Elapsed.TotalMilliseconds > worstWindowMs)
                    worstWindowMs = windowWatch.Elapsed.TotalMilliseconds;
                if (progress is not null &&
                    (completed % Math.Max(1, windows / 20) == 0 || completed == windows))
                {
                    snapshot = BuildSampledProfile(windowPeaks, windowDone, duration, buckets);
                }
            }

            if (snapshot is not null)
                progress!.Report(snapshot);

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        var result = BuildSampledProfile(windowPeaks, windowDone, duration, buckets);
        var nonZero = result.Count(p => p > 0.005);
        AppLog.Write(
            $"waveform sample: {windows} windows x {windowLength:0.##}s in {sw.ElapsedMilliseconds} ms" +
            $" (worst window {worstWindowMs:0} ms, {WaveformWindowParallelism} at a time, below normal)" +
            $" - {buckets} buckets, nonzero={nonZero}");
        return result;
    }

    /// <summary>Turns completed window peaks into a full-bucket profile: gaps
    /// take the nearest measured value on the outside and a straight line
    /// between neighbours inside, normalized by the loudest window.</summary>
    private static double[] BuildSampledProfile(
        double[] windowPeaks,
        bool[] windowDone,
        double durationSeconds,
        int buckets)
    {
        var windows = windowPeaks.Length;
        var result = new double[buckets];
        if (windows == 0)
            return result;

        // Nearest measured value to the left (and, for the leading gap, the
        // first measured value to the right).
        var values = new double[windows];
        var last = 0.0;
        var seen = false;
        for (var i = 0; i < windows; i++)
        {
            if (windowDone[i])
            {
                last = windowPeaks[i];
                seen = true;
            }
            values[i] = seen ? last : 0.0;
        }

        var firstMeasured = Array.IndexOf(windowDone, true);
        if (firstMeasured < 0)
            return result;
        for (var i = 0; i < firstMeasured; i++)
            values[i] = windowPeaks[firstMeasured];

        var globalMax = 0.0;
        foreach (var v in values)
            if (v > globalMax)
                globalMax = v;
        if (globalMax <= 0)
            return result;

        var slot = Math.Max(durationSeconds, 1.0) / windows;
        for (var b = 0; b < buckets; b++)
        {
            var t = (b + 0.5) / buckets * durationSeconds;
            var pos = t / slot - 0.5;
            double value;
            if (pos <= 0)
            {
                value = values[0];
            }
            else if (pos >= windows - 1)
            {
                value = values[windows - 1];
            }
            else
            {
                var i0 = (int)pos;
                var fraction = pos - i0;
                value = values[i0] * (1 - fraction) + values[i0 + 1] * fraction;
            }

            result[b] = Math.Clamp(value / globalMax, 0.0, 1.0);
        }

        return result;
    }

    /// <summary>Decodes one short window into a detailed peak profile. The
    /// magnified trim view draws this instead of the film-wide profile, whose
    /// buckets cover minutes: only the window's audio is read, so this costs a
    /// few tens of milliseconds even on a 20 GB film.</summary>
    public static Task<double[]> GenerateRangePeaksAsync(
        string path,
        double startSeconds,
        double lengthSeconds,
        int buckets = WaveformBucketCount,
        CancellationToken ct = default)
    {
        var ffmpeg = FindFfmpeg()
            ?? throw new InvalidOperationException(
                "ffmpeg.exe was not found. Install ffmpeg or place ffmpeg.exe next to the player to see the audio waveform.");

        var length = Math.Max(0.25, lengthSeconds);
        return Task.Run(
            () => DecodeRangePeaks(ffmpeg, path, Math.Max(0.0, startSeconds), length, Math.Clamp(buckets, 16, 4000), ct),
            ct);
    }

    private static double[] DecodeRangePeaks(
        string ffmpeg,
        string path,
        double startSeconds,
        double lengthSeconds,
        int buckets,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(Fmt(startSeconds));
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add(Fmt(lengthSeconds));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(path);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0?");
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(WaveformSampleRate.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-threads");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("s16le");
        psi.ArgumentList.Add("-");

        var result = new double[buckets];
        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            return result;
        HelperJob.Attach(proc);

        _ = proc.StandardError.ReadToEndAsync();
        var peaks = new long[buckets];
        var samplesPerBucket = Math.Max(1.0, WaveformSampleRate * lengthSeconds / buckets);
        var buffer = new byte[16384];
        var lowByte = (byte)0;
        var haveLow = false;
        var sampleIndex = 0L;
        var globalMax = 0L;
        try
        {
            int read;
            while ((read = proc.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                for (var i = 0; i < read; i++)
                {
                    if (!haveLow)
                    {
                        lowByte = buffer[i];
                        haveLow = true;
                        continue;
                    }

                    var v = (short)((buffer[i] << 8) | lowByte);
                    var abs = v < 0 ? -v : v;
                    var b = (int)(sampleIndex / samplesPerBucket);
                    if (b >= buckets)
                        b = buckets - 1;
                    if (abs > peaks[b])
                        peaks[b] = abs;
                    if (abs > globalMax)
                        globalMax = abs;

                    sampleIndex++;
                    haveLow = false;
                }
            }

            proc.WaitForExit(15_000);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill();
            }
            catch
            {
                // Best effort.
            }
        }

        if (globalMax > 0)
        {
            for (var b = 0; b < buckets; b++)
                result[b] = (double)peaks[b] / globalMax;
        }

        return result;
    }

    /// <summary>ffmpeg's wording when the output ends up with no stream to
    /// write - here, a file that has no audio track to map. Used to tell that
    /// apart from a track that exists but cannot be decoded.</summary>
    private static bool IsMissingAudioStream(string stderr)
        => stderr.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase)
           || stderr.Contains("matches no streams", StringComparison.OrdinalIgnoreCase);

    /// <summary>Full decode for short files: one streaming pass, exact
    /// per-bucket peaks, normalized by the overall maximum.</summary>
    private static double[] GenerateFullPeaks(string ffmpeg, string path, double durationSeconds, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(path);
        psi.ArgumentList.Add("-map");
        // Optional map: a file with no audio track then leaves the output with
        // no streams at all, which ffmpeg refuses to write. That case is
        // recognised below and drawn as silence instead of failing the pass.
        psi.ArgumentList.Add("0:a:0?");
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(WaveformSampleRate.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("s16le");
        psi.ArgumentList.Add("-");

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new InvalidOperationException("ffmpeg could not be started for the waveform.");
        HelperJob.Attach(proc);
        LowerPriority(proc);

        // Drain stderr on a worker so a full pipe buffer can never stall the
        // stdout read below, keeping the tail for diagnosis if ffmpeg fails.
        var errorLog = new StringBuilder();
        proc.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { Length: > 0 } line && errorLog.Length < 8192)
                errorLog.AppendLine(line);
        };
        proc.BeginErrorReadLine();

        var buckets = WaveformBucketCount;
        var peaks = new long[buckets];
        var samplesPerBucket = Math.Max(1.0, WaveformSampleRate * Math.Max(durationSeconds, 1.0) / buckets);

        var buffer = new byte[8192];
        var lowByte = (byte)0;
        var haveLow = false;
        var sampleIndex = 0L;
        var globalMax = 0;

        try
        {
            int read;
            while ((read = proc.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                for (var i = 0; i < read; i++)
                {
                    if (!haveLow)
                    {
                        lowByte = buffer[i];
                        haveLow = true;
                        continue;
                    }

                    // s16le: low byte first, then high byte.
                    var v = (buffer[i] << 8) | lowByte;
                    if (v >= 0x8000)
                        v -= 0x10000;
                    var abs = v < 0 ? -v : v;

                    var b = (int)(sampleIndex / samplesPerBucket);
                    if (b >= buckets)
                        b = buckets - 1;
                    if (abs > peaks[b])
                        peaks[b] = abs;
                    if (abs > globalMax)
                        globalMax = abs;

                    sampleIndex++;
                    haveLow = false;
                }
            }

            if (!proc.WaitForExit(120_000))
            {
                try { proc.Kill(); } catch { /* already gone */ }
            }

            // WaitForExit(timeout) does not wait for the asynchronous stderr
            // handlers to finish, and the no-audio test below reads what they
            // collected. The process has already exited, so this returns at once.
            if (proc.HasExited)
            {
                try { proc.WaitForExit(); } catch { /* already gone */ }
            }

            if (proc.HasExited && proc.ExitCode != 0)
            {
                // A file with no audio track is not a failure: ffmpeg refuses
                // to open an output that has no streams, which is exactly what
                // an optional `0:a:0?` map produces for picture-only media. The
                // strip is drawn flat, like a track of pure silence, and no
                // error reaches the user - a clip without sound is a normal
                // thing to open, not a broken one.
                if (sampleIndex == 0 && IsMissingAudioStream(errorLog.ToString()))
                {
                    AppLog.Write(
                        $"waveform pass: {Path.GetFileName(path)} - no audio track, drawing silence");
                    return new double[buckets];
                }

                var tail = errorLog.Length > 1600 ? errorLog.ToString()[^1600..] : errorLog.ToString();
                throw new InvalidOperationException(
                    "ffmpeg could not decode the audio track for the waveform." +
                    (string.IsNullOrWhiteSpace(tail) ? string.Empty : "\n" + tail.Trim()));
            }
        }
        finally
        {
            // A cancellation in the read loop leaves ffmpeg writing into a
            // pipe nobody drains, so make sure it cannot outlive this call.
            try
            {
                if (!proc.HasExited)
                    proc.Kill();
            }
            catch
            {
                // Best effort.
            }
        }

        // No audio stream, or pure silence: return an all-zero profile. The
        // timeline draws its baseline from this, so the strip is still
        // readable instead of being blank.
        AppLog.Write(
            $"waveform pass: {Path.GetFileName(path)} - samples={sampleIndex} max={globalMax}" +
            $" exit={(proc.HasExited ? proc.ExitCode : -999)} in {sw.ElapsedMilliseconds} ms (below normal)");
        var result = new double[buckets];
        if (globalMax > 0)
        {
            for (var b = 0; b < buckets; b++)
                result[b] = (double)peaks[b] / globalMax;
        }
        return result;
    }
}
