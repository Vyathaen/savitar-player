using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SavitarPlayer.Services;

/// <summary>What the translation row needs to draw itself.</summary>
public sealed record TranslateState(
    bool WorkerPresent,
    bool ModelInstalled,
    long InstalledBytes,
    string Headline,
    string Detail,
    bool CanDownload);

/// <summary>
/// One translator process, kept open while a transcript is being translated:
/// the model load is the expensive part (about half a second for the int8
/// build), so it happens once per film rather than once per batch. Requests are
/// serialised, because the worker answers one line at a time.
/// </summary>
public sealed class TranslationSession : IDisposable, IAsyncDisposable
{
    private readonly Process _process;
    private readonly WorkerGate _gate = new();
    private readonly StringBuilder _errors = new();

    private TranslationSession(Process process)
    {
        _process = process;
        _process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { Length: > 0 } line)
                _errors.AppendLine(line);
        };
        _process.BeginErrorReadLine();
    }

    /// <summary>Starts the worker and waits for the model to be loaded.</summary>
    public static async Task<TranslationSession> StartAsync(
        string python, string worker, string modelFolder, int threads,
        CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo
        {
            FileName = python,
            Arguments = BuildArguments(worker, modelFolder, threads),
            WorkingDirectory = Path.GetDirectoryName(worker) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["PYTHONUTF8"] = "1";

        var process = new Process { StartInfo = start };
        process.Start();
        HelperJob.Attach(process);
        var session = new TranslationSession(process);

        var ready = await process.StandardOutput.ReadLineAsync(cancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
        string[]? texts = null;
        string? error = null;
        var started = ready is not null && ReadReply(ready, out texts, out error) && texts is not null;
        if (!started)
        {
            session.Dispose();
            throw new InvalidOperationException(
                "the translator did not start: " + (error ?? session.Errors()));
        }

        return session;
    }

    /// <summary>
    /// The worker is started through <c>-c</c> rather than as a script, because
    /// the bundled Python carries a <c>python312._pth</c> file, and a <c>._pth</c>
    /// runtime ignores <c>PYTHONPATH</c> entirely: the runtime folder has to be
    /// put on <c>sys.path</c> from inside the interpreter.
    /// </summary>
    public static string BuildArguments(string worker, string modelFolder, int threads)
    {
        var script =
            "import sys, runpy; " +
            $"sys.path.insert(0, r'{TranslationService.RuntimeFolder}'); " +
            $"sys.argv = [r'{worker}', r'{modelFolder}', '{threads}']; " +
            $"runpy.run_path(r'{worker}', run_name='__main__')";
        return "-X utf8 -c \"" + script + "\"";
    }

    /// <summary>Translates a batch of cue lines, keeping their order.</summary>
    public Task<string[]> TranslateAsync(
        string source, string target, IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default)
    {
        if (texts.Count == 0)
            return Task.FromResult(Array.Empty<string>());

        return _gate.RunAsync(async token =>
        {
            if (_process.HasExited)
                throw new InvalidOperationException("the translator is no longer running");

            var request = JsonSerializer.Serialize(new
            {
                src = source,
                tgt = target,
                texts
            });
            await _process.StandardInput.WriteLineAsync(request.AsMemory(), token);
            await _process.StandardInput.FlushAsync(token);

            var line = await _process.StandardOutput.ReadLineAsync(token).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(120), token);
            if (line is null)
                throw new InvalidOperationException("the translator stopped answering");

            string[]? translated = null;
            string? error = null;
            if (!ReadReply(line, out translated, out error) || translated is null)
                throw new InvalidOperationException(error ?? "the translator returned no text");

            if (translated.Length != texts.Count)
                throw new InvalidOperationException(
                    $"the translator returned {translated.Length} lines for {texts.Count}");

            return translated;
        }, cancellationToken);
    }

    private static bool ReadReply(string line, out string[]? texts, out string? error)
    {
        texts = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                if (root.TryGetProperty("ready", out var ready) && ready.ValueKind == JsonValueKind.True)
                {
                    texts = Array.Empty<string>();
                    return true;
                }

                if (root.TryGetProperty("texts", out var array))
                {
                    texts = array.EnumerateArray()
                        .Select(item => item.GetString() ?? string.Empty)
                        .ToArray();
                    return true;
                }

                texts = Array.Empty<string>();
                return true;
            }

            error = root.TryGetProperty("error", out var message)
                ? message.GetString()
                : "the translator reported a failure";
            return false;
        }
        catch (JsonException ex)
        {
            error = "the translator said something that is not JSON: " + ex.Message;
            return false;
        }
    }

    /// <summary>Whatever the worker wrote to stderr, for a failure message.</summary>
    public string Errors() => _errors.ToString().Trim();

    /// <summary>
    /// Stops the worker and leaves nothing for an in-flight translate to trip
    /// over. The order is the point (0.60.6): close the worker's stdin so it
    /// exits on its own, kill it if it does not, and only then wait for the call
    /// that may still be inside the gate - a reply can land between the close and
    /// the kill. Disposing the gate before that wait is what used to make the
    /// translate's own <c>Release</c> throw <see cref="ObjectDisposedException"/>
    /// from its <c>finally</c>, on a shutdown path nobody was watching. Safe from a
    /// worker thread: both waits are bounded, and the in-flight call's
    /// continuation never needs this thread.
    /// </summary>
    public void Dispose()
    {
        if (!_gate.BeginClose())
            return;

        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(1500))
                    _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("translate: could not stop the worker - " + ex.Message);
        }

        // Stopping the worker unblocked a translate that was waiting for a
        // reply, so this is short; the bound is for a worker that ignored both
        // signals. Past it neither the gate nor the process handle may be
        // disposed: a call is still inside, and disposing either under it hands
        // that call an ObjectDisposedException - the very thing this ordering
        // exists to remove. The worker is already stopped, so the handles simply
        // go to the GC with the session.
        if (!_gate.WaitQuiet(TimeSpan.FromSeconds(5)))
        {
            AppLog.Write(
                "translate: a translate call was still inside the gate 5 s into shutdown; " +
                "the worker is stopped and the gate and process handle are left to the GC");
            return;
        }

        try
        {
            _process.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Write("translate: could not dispose the worker handle - " + ex.Message);
        }
    }

    /// <summary>The same shutdown, off the calling thread.</summary>
    public ValueTask DisposeAsync() => new(Task.Run(Dispose));
}

/// <summary>
/// Translation of a transcript into any of NLLB-200's 202 languages, offline.
///
/// The model is one of the files in <see cref="SubtitlesPackService"/>'s archive -
/// the same download that brings the speech models - and lands in
/// <c>packages\translate\model</c>; the runtime (CTranslate2 + SentencePiece,
/// 69 MB) ships inside the player and is driven by the Python the VapourSynth
/// runtime already brings, so nothing has to be installed for translation to
/// work once the model is on disk.
/// </summary>
public static class TranslationService
{
    public const string ModelFileName = "model.bin";
    public const string VocabularyFileName = "sentencepiece.bpe.model";

    /// <summary>One folder for everything downloaded, as with the speech models.</summary>
    public static string Folder => Path.Combine(AsrService.PackagesFolder, "translate");

    public static string ModelFolder => Path.Combine(Folder, "model");

    public static string ModelPath => Path.Combine(ModelFolder, ModelFileName);

    /// <summary>The Python the VapourSynth runtime already ships.</summary>
    public static string? PythonExe
    {
        get
        {
            var path = Path.Combine(AsrService.PlayerFolder, "vapoursynth", "python.exe");
            return File.Exists(path) ? path : null;
        }
    }

    public static string WorkerScript => Path.Combine(
        AsrService.PlayerFolder, "translate", "translate_worker.py");

    public static string RuntimeFolder => Path.Combine(
        AsrService.PlayerFolder, "translate", "site");

    public static bool WorkerPresent =>
        File.Exists(WorkerScript) && Directory.Exists(RuntimeFolder) && PythonExe is not null;

    public static bool ModelInstalled =>
        File.Exists(ModelPath) && File.Exists(Path.Combine(ModelFolder, VocabularyFileName));

    /// <summary>
    /// Threads the translator may take: half the physical cores. The recogniser
    /// keeps its own share, and both are latency-tolerant - translation trails
    /// the transcript by a batch, never blocks playback.
    /// </summary>
    public static int ThreadsFor(int logicalCores)
    {
        var physical = logicalCores > 2 && logicalCores % 2 == 0 ? logicalCores / 2 : logicalCores;
        return Math.Max(2, physical / 2);
    }

    /// <summary>The row's own line, before anything is running.</summary>
    public static TranslateState Detect(string? target)
    {
        var installed = ModelInstalled;
        var bytes = installed ? DirectorySize(ModelFolder) : 0L;
        var language = TranslationLanguages.NameOf(target);
        var headline = !installed
            ? $"Translate to {language} · part of the {SubtitlesPackService.SizeLabel} pack"
            : $"Translate to {language} · ready";
        var detail = !installed
            ? $"Offline translation into {TranslationLanguages.All.Count} languages with NLLB-200 (int8): it arrives in the subtitles pack, then works with no network."
            : $"NLLB-200 int8 · {ComputePackService.FormatBytes(bytes)} on disk · about 0.06 s per cue on this class of CPU, half the physical cores while it runs.";

        return new TranslateState(
            WorkerPresent,
            installed,
            bytes,
            headline,
            detail,
            CanDownload: WorkerPresent && !installed);
    }

    /// <summary>
    /// Extracts the model archive into <see cref="ModelFolder"/>. Every entry is
    /// flattened to its file name and a name that would escape the folder is
    /// refused - the archive is downloaded, so it is not trusted.
    /// </summary>
    public static void Extract(string archive)
    {
        Directory.CreateDirectory(ModelFolder);
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;

            var name = Path.GetFileName(entry.FullName);
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                continue;

            var destination = Path.GetFullPath(Path.Combine(ModelFolder, name));
            if (!destination.StartsWith(ModelFolder + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"archive entry escapes the model folder: {entry.FullName}");

            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    private static long DirectorySize(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Sum(file =>
                {
                    try
                    {
                        return new FileInfo(file).Length;
                    }
                    catch (Exception)
                    {
                        return 0L;
                    }
                });
        }
        catch (Exception)
        {
            return 0L;
        }
    }
}
