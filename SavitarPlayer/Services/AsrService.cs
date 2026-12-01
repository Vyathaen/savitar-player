using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SavitarPlayer.Services;

/// <summary>What the subtitles card needs to draw itself.</summary>
public sealed record AsrState(
    bool EnginePresent,
    bool Gpu,
    AsrModel Model,
    bool Installed,
    long InstalledBytes,
    bool Cached,
    string CueFile,
    string Headline,
    string Detail,
    bool CanDownload);

/// <summary>The outcome of one transcription pass.</summary>
public sealed record AsrRun(
    int Cues,
    TimeSpan Elapsed,
    bool Cancelled,
    string Language = "en",
    IReadOnlyList<IReadOnlyList<AsrWord>>? Aligned = null);

/// <summary>
/// Speech recognition over the playing file, using a bundled whisper.cpp build
/// and weights downloaded on demand.
///
/// Three rules shape this class:
/// - <b>nothing is resident until asked for.</b> The engine is a separate
///   process, the weights are a file read by that process, and no code here runs
///   at all while the card is Off. Off is the shipped default, so a machine that
///   never turns subtitles on pays nothing in RAM, VRAM, CPU or GPU.
/// - <b>the GPU is preferred, the CPU is the fallback.</b> The bundled build
///   carries both backends; with no Vulkan device it simply runs on the CPU, and
///   the card says which one is in use instead of pretending.
/// - <b>downloads are verified, never trusted.</b> Each weight file is checked
///   against the SHA-256 published here before it is moved into place, and a
///   stalled connection is dropped instead of holding the card for ever.
/// </summary>
public static class AsrService
{
    /// <summary>Where downloaded things live: one folder, beside the player.</summary>
    public const string PackagesFolderName = "packages";

    /// <summary>The bundled engine, next to the executable like <c>mpv\</c>.</summary>
    public const string EngineFolderName = "asr";

    public const string EngineExeName = "whisper-cli.exe";

    /// <summary>Getting the first byte is where a dead host is noticed.</summary>
    public static readonly TimeSpan StallTimeout = ComputePackService.StallTimeout;

    private static readonly Regex SegmentPattern = new(
        @"^\s*\[(\d+):(\d+):(\d+)[.,](\d+)\s*-->\s*(\d+):(\d+):(\d+)[.,](\d+)\]\s*(.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LanguagePattern = new(
        @"auto-detected language:\s*([a-zA-Z]{2,3})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ProgressPattern = new(
        @"progress\s*=\s*(\d+)\s*%",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The player's own folder, which everything downloaded sits beside.</summary>
    public static string PlayerFolder => ComputePackService.PlayerFolder;

    /// <summary>Same fallback as the compute pack, for a read-only install folder.</summary>
    public static string UserPackagesFolder => Path.Combine(
        ComputePackService.UserFolder, PackagesFolderName);

    public static string PackagesFolder => Path.Combine(PlayerFolder, PackagesFolderName);

    public static string AsrFolder => Path.Combine(PackagesFolder, "asr");

    public static string ModelsFolder => Path.Combine(AsrFolder, "models");

    public static string CueFolder => Path.Combine(AsrFolder, "cues");

    public static string EngineFolder => Path.Combine(PlayerFolder, EngineFolderName);

    /// <summary>The engine executable, or null when the build does not carry one.</summary>
    public static string? EngineExe
    {
        get
        {
            var path = Path.Combine(EngineFolder, EngineExeName);
            return File.Exists(path) ? path : null;
        }
    }

    public static bool GpuAvailable => VulkanProbe.Selected is not null;

    /// <summary>"GPU" or "CPU": the backend this machine will actually use.</summary>
    public static string EngineLabel => GpuAvailable ? "GPU" : "CPU";

    public static bool IsInstalled(AsrModel model) =>
        File.Exists(ModelPath(model));

    public static string ModelPath(AsrModel model) => Path.Combine(ModelsFolder, model.FileName);

    /// <summary>
    /// Bumped whenever a change alters what a transcript says - the cue rules,
    /// the annotations they drop, the timing they place. It is part of the cache
    /// key, so a fixed transcript is not shadowed by the one the old rules wrote:
    /// a file already transcribed keeps its old cues forever otherwise, and the
    /// fix only reaches someone who never played that film.
    /// </summary>
    public const string CueRulesVersion = "3";

    /// <summary>
    /// Where a file's cues are cached. The key carries the path, the size, the
    /// write time and the rules version, so a re-encoded or replaced file at the
    /// same path transcribes again instead of playing another cut's words, and a
    /// change to the cue rules retires the transcripts the old ones wrote.
    /// </summary>
    public static string CueFileFor(string videoPath, string? language = null)
    {
        string key;
        try
        {
            var info = new FileInfo(videoPath);
            var target = language ?? string.Empty;
            key = string.Create(CultureInfo.InvariantCulture,
                $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{target}|{CueRulesVersion}");
        }
        catch (Exception)
        {
            key = videoPath + "|" + (language ?? "") + "|" + CueRulesVersion;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))
            .ToLowerInvariant()[..12];
        var stem = SafeStem(Path.GetFileNameWithoutExtension(videoPath));
        return Path.Combine(CueFolder, $"{stem}-{hash}.srt");
    }

    /// <summary>A file name that survives every path rule, from an arbitrary stem.</summary>
    public static string SafeStem(string stem)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(stem.Length);
        foreach (var c in stem)
            builder.Append(Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c);

        var safe = builder.ToString().Trim('_');
        if (safe.Length == 0)
            safe = "subtitles";
        return safe.Length > 48 ? safe[..48] : safe;
    }

    /// <summary>The card, drawn from what is on disk right now.</summary>
    public static AsrState Detect(string? videoPath, string? language = null)
    {
        var model = AsrCatalog.Model;
        var installed = IsInstalled(model);
        var exe = EngineExe;
        var gpu = GpuAvailable;
        var cueFile = videoPath is null ? string.Empty : CueFileFor(videoPath, language);
        var cached = cueFile.Length > 0 && File.Exists(cueFile) &&
                     new FileInfo(cueFile).Length > 0;
        var bytes = installed ? new FileInfo(ModelPath(model)).Length : 0L;

        string headline;
        if (exe is null)
            headline = "Engine missing";
        else if (!installed)
            headline = $"{model.Id} · {model.SizeLabel} to download";
        else if (cached)
            headline = $"{model.Id} on the {EngineLabel} · this file is transcribed";
        else
            headline = $"{model.Id} on the {EngineLabel} · ready";

        var detail = exe is null
            ? "The speech engine is not in this install, so automatic subtitles cannot run."
            : $"{model.Detail} · {CostLine(model, gpu)}";

        return new AsrState(
            EnginePresent: exe is not null,
            Gpu: gpu,
            Model: model,
            Installed: installed,
            InstalledBytes: bytes,
            Cached: cached,
            CueFile: cueFile,
            Headline: headline,
            Detail: detail,
            CanDownload: exe is not null && !installed);
    }

    /// <summary>
    /// What running this model costs, in the units the user cares about. The GPU
    /// row is the measured behaviour: the CPU drops to about 1.2 cores and the
    /// model sits in VRAM, against every core of the machine on the CPU path.
    /// </summary>
    public static string CostLine(AsrModel model, bool gpu) => gpu
        ? $"Uses the GPU: {model.VramMb} MB of VRAM and about 1.2 of {Environment.ProcessorCount} cores while it runs."
        : $"No GPU: uses {AsrCatalog.ThreadsFor(Environment.ProcessorCount)} of {Environment.ProcessorCount} cores and about {model.RamMb} MB of RAM while it runs.";

    /// <summary>
    /// Transcribes a file, reporting each cue as it is produced so subtitles
    /// appear while the film plays instead of after the whole film is done.
    /// </summary>
    public static async Task<AsrRun> TranscribeAsync(
        string videoPath,
        AsrModel model,
        int threads,
        bool translateToEnglish,
        IProgress<AsrCue>? cues,
        IProgress<double>? progress,
        CancellationToken cancellationToken = default)
    {
        var exe = EngineExe ?? throw new InvalidOperationException(
            "the speech engine is not installed");
        if (!File.Exists(ModelPath(model)))
            throw new FileNotFoundException("the speech model is not downloaded", ModelPath(model));

        var ffmpeg = VideoTrimService.FindFfmpeg()
                     ?? throw new InvalidOperationException("ffmpeg was not found, so the audio cannot be extracted");

        Directory.CreateDirectory(CueFolder);
        var wav = Path.Combine(Path.GetTempPath(),
            $"savitar-asr-{Guid.NewGuid():N}.wav");
        var started = Stopwatch.StartNew();
        var cueCount = 0;

        // The aligner's own output, beside the audio. Only the JSON is asked
        // for, so the pass writes one file to read and delete.
        var aligned = Path.Combine(Path.GetTempPath(), $"savitar-asr-{Guid.NewGuid():N}");
        var preset = translateToEnglish ? null : DtwPreset(model);

        try
        {
            await ExtractAudioAsync(ffmpeg, videoPath, wav, cancellationToken);

            var args = new StringBuilder()
                .Append("-m \"").Append(ModelPath(model)).Append("\" ")
                .Append("-f \"").Append(wav).Append("\" ")
                .Append("-t ").Append(threads.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append("-bs 5 -bo 5 -np --print-progress")
                .Append(translateToEnglish ? " --translate" : string.Empty)
                // Flash attention never materialises the cross-attention weights
                // the DTW aligner reads: with it on, every token's time reads -1
                // and nothing says so. Turning it off also measured 1.5 points
                // better WER on the film (24.85 % -> 23.30 %).
                .Append(preset is null
                    ? string.Empty
                    : $" -nfa -dtw {preset} -ojf -of \"{aligned}\"")
                .ToString();

            using var process = StartEngine(exe, args);
            try
            {
                var detected = "en";
                var stderr = DrainProgress(process.StandardError, progress,
                    code => detected = code);
                var cancelled = false;
                var line = await process.StandardOutput.ReadLineAsync(cancellationToken);
                while (line is not null)
                {
                    // With an aligner the track is rebuilt from the engine's own
                    // word times when the pass ends, so the half-timed stream is
                    // not shown: it would appear and then be replaced a minute
                    // later. The JSON the aligner writes is only complete at the
                    // end, which is why this path reports no cues while it runs.
                    if (preset is null &&
                        TryParseSegment(line, out var start, out var end, out var text))
                    {
                        foreach (var cue in AsrCueRules.Split(start, end, text))
                        {
                            cues?.Report(cue);
                            cueCount++;
                        }
                    }

                    line = await process.StandardOutput.ReadLineAsync(cancellationToken);
                }

                await process.WaitForExitAsync(cancellationToken);
                await stderr;
                return new AsrRun(cueCount, started.Elapsed, cancelled, detected,
                    preset is null ? null : ReadAligned(aligned + ".json"));
            }
            finally
            {
                // Turning the card off, changing the language or opening another
                // file cancels the read below; disposing the handle would not
                // stop the recogniser, which then spent the rest of the film on
                // the GPU with nobody reading it.
                HelperProcess.Terminate(process);
            }
        }
        catch (OperationCanceledException)
        {
            return new AsrRun(cueCount, started.Elapsed, true);
        }
        finally
        {
            try
            {
                if (File.Exists(wav))
                    File.Delete(wav);
                if (File.Exists(aligned + ".json"))
                    File.Delete(aligned + ".json");
            }
            catch (Exception ex)
            {
                AppLog.Write("asr: could not remove the temporary audio - " + ex.Message);
            }
        }
    }

    /// <summary>
    /// The alignment-head preset the engine needs for word times, taken from the
    /// model's own file name: <c>ggml-base.en.bin</c> is <c>base.en</c>. These are
    /// the engine's spellings, not ours, and a model it does not list gets no
    /// alignment at all - the transcript then keeps the segment-window timing
    /// instead of a guess.
    /// </summary>
    public static string? DtwPreset(AsrModel model)
    {
        var name = Path.GetFileNameWithoutExtension(model.FileName);
        if (name.StartsWith("ggml-", StringComparison.OrdinalIgnoreCase))
            name = name[5..];

        return name.ToLowerInvariant() switch
        {
            "tiny" or "tiny.en" or "base" or "base.en" or "small" or "small.en" or
                "medium" or "medium.en" or "large.v3.turbo" => name.ToLowerInvariant(),
            "large-v1" => "large.v1",
            "large-v2" => "large.v2",
            "large-v3" => "large.v3",
            _ => null
        };
    }

    /// <summary>
    /// Reads the engine's JSON into one word list per segment. Every token
    /// carries <c>t_dtw</c>, the time its own audio was aligned to, in
    /// centiseconds and absolute in the file; a word runs from the end of the
    /// token before it to its own end. Taking a word's own time as its start is
    /// what made every cue about 0.3 s late in the measurement, so the previous
    /// token's time is the start, and the first word of a segment (which has no
    /// previous token) starts a quarter of a second before its own end.
    /// </summary>
    private static IReadOnlyList<IReadOnlyList<AsrWord>>? ReadAligned(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            using var document = System.Text.Json.JsonDocument.Parse(
                File.ReadAllText(path, Encoding.UTF8));
            if (!document.RootElement.TryGetProperty("transcription", out var segments))
                return null;

            var aligned = new List<IReadOnlyList<AsrWord>>();
            foreach (var segment in segments.EnumerateArray())
            {
                var segmentStart = segment.TryGetProperty("offsets", out var offsets) &&
                                   offsets.TryGetProperty("from", out var from)
                    ? from.GetDouble() / 1000.0
                    : 0.0;

                var words = new List<AsrWord>();
                double previous = -1;
                if (!segment.TryGetProperty("tokens", out var tokens))
                    continue;

                foreach (var token in tokens.EnumerateArray())
                {
                    var text = token.TryGetProperty("text", out var value)
                        ? value.GetString() ?? string.Empty
                        : string.Empty;
                    // The engine's own timestamp markers and the blank padding
                    // tokens carry no words.
                    if (text.StartsWith("[_", StringComparison.Ordinal) || text.Trim().Length == 0)
                        continue;

                    var dtw = token.TryGetProperty("t_dtw", out var time) ? time.GetDouble() : -1;
                    if (dtw < 0)
                        continue;

                    var end = dtw / 100.0;
                    var start = previous > 0
                        ? previous / 100.0
                        : Math.Max(segmentStart, end - 0.25);

                    if (words.Count == 0 || text.StartsWith(' '))
                        words.Add(new AsrWord(start, end, text));
                    else
                        words[^1] = words[^1] with { End = end, Text = words[^1].Text + text };

                    previous = dtw;
                }

                if (words.Count > 0)
                    aligned.Add(words);
            }

            return aligned.Count > 0 ? aligned : null;
        }
        catch (Exception ex)
        {
            AppLog.Write("asr: the aligner's output could not be read - " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Extracts the soundtrack as the 16 kHz mono PCM the recogniser expects.
    /// Bounded like every other ffmpeg call in the player: a stuck decode is
    /// killed rather than left holding the file.
    /// </summary>
    private static async Task ExtractAudioAsync(
        string ffmpeg, string videoPath, string wav, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                Arguments = $"-hide_banner -v error -nostdin -y -i \"{videoPath}\" " +
                            $"-vn -ac 1 -ar 16000 -c:a pcm_s16le \"{wav}\""
            }
        };

        process.Start();
        HelperJob.Attach(process);
        try
        {
            var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0 || !File.Exists(wav))
                throw new InvalidOperationException(
                    "the audio could not be extracted: " + stderr.Trim());
        }
        finally
        {
            // Same rule as the recogniser: a cancelled pass must not leave
            // ffmpeg writing a temporary track nobody will read.
            HelperProcess.Terminate(process);
        }
    }

    private static Process StartEngine(string exe, string arguments)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        process.Start();
        HelperJob.Attach(process);
        return process;
    }

    /// <summary>
    /// Reads the engine's own percentage line (the card's progress) and the
    /// language it identified (what a translation has to translate from).
    /// </summary>
    private static async Task DrainProgress(
        StreamReader reader, IProgress<double>? progress, Action<string>? onLanguage = null)
    {
        var last = -1;
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                var language = LanguagePattern.Match(line);
                if (language.Success)
                    onLanguage?.Invoke(language.Groups[1].Value);

                var match = ProgressPattern.Match(line);
                if (!match.Success)
                    continue;

                if (!int.TryParse(match.Groups[1].Value, out var percent) || percent == last)
                    continue;
                last = percent;
                progress?.Report(percent);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("asr: progress reader stopped - " + ex.Message);
        }
    }

    /// <summary>One <c>[00:00:01.200 --&gt; 00:00:04.500]  text</c> line.</summary>
    public static bool TryParseSegment(string line, out double start, out double end, out string text)
    {
        start = 0;
        end = 0;
        text = string.Empty;

        var match = SegmentPattern.Match(line ?? string.Empty);
        if (!match.Success)
            return false;

        start = Seconds(match.Groups[1].Value, match.Groups[2].Value,
            match.Groups[3].Value, match.Groups[4].Value);
        end = Seconds(match.Groups[5].Value, match.Groups[6].Value,
            match.Groups[7].Value, match.Groups[8].Value);
        text = match.Groups[9].Value.Trim();
        return text.Length > 0;
    }

    private static double Seconds(string hours, string minutes, string seconds, string fraction)
    {
        var h = int.Parse(hours, CultureInfo.InvariantCulture);
        var m = int.Parse(minutes, CultureInfo.InvariantCulture);
        var s = int.Parse(seconds, CultureInfo.InvariantCulture);
        var f = int.Parse(fraction.Length == 2 ? fraction + "0" : fraction,
            CultureInfo.InvariantCulture);
        return h * 3600 + m * 60 + s + f / 1000.0;
    }

    /// <summary>
    /// Writes the cues collected so far to a cue file. The caller re-reads the
    /// same file in the player, so a growing transcript costs no more than the
    /// timestamp refresh of one subtitle track.
    /// </summary>
    public static void WriteCueFile(string path, IEnumerable<AsrCue> cues)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, AsrCueRules.Srt(cues), new UTF8Encoding(false));
        // A player reading the file while it is rewritten sees a whole file, not
        // a half-written one.
        File.Move(temp, path, overwrite: true);
    }
}
