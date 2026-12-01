using System.IO;
using System.Text.Json;

namespace SavitarPlayer.Services;

/// <summary>Opening metadata a plan needs, as stored in the probe cache.</summary>
public readonly record struct CachedProbe(
    int Width,
    int Height,
    double Fps,
    double Duration,
    bool IsHdr,
    int BitDepth);

/// <summary>
/// Remembers the result of the headless mpv probe (resolution, frame rate,
/// duration) so reopening a file skips it. The probe costs ~240 ms because it
/// starts a second mpv, waits for the file to load, and reads properties back;
/// that is the single largest part of "open media" after the window itself.
///
/// An entry is only used while the file's length and last-write time still
/// match, so a re-encode or replacement invalidates it by inspection rather
/// than by guesswork. Everything else the media panel shows (codecs, HDR
/// matrix, hardware decoding) is read from the playing mpv instance afterwards
/// and is not cached here.
/// </summary>
public static class MediaProbeCache
{
    private const int MaxEntries = 40;

    private static readonly object Gate = new();
    private static Dictionary<string, Entry>? _entries;
    private static long _useCounter;

    private static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SavitarPlayer",
        // v3 adds the bit depth (the deband tier reads it); a v2 entry would
        // send a 10-bit file through the 8-bit pass. v2 added the HDR flag for
        // the same reason, and a v1 file would report HDR content as SDR.
        "probe-cache-v3.json");

    public static bool TryGet(string path, out CachedProbe probe)
    {
        probe = default;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        long length;
        long ticks;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return false;
            length = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch
        {
            return false;
        }

        lock (Gate)
        {
            var entries = Load();
            if (!entries.TryGetValue(Key(path), out var entry))
                return false;

            if (entry.Length != length || entry.LastWriteTicks != ticks)
            {
                entries.Remove(Key(path));
                return false;
            }

            entry.Used = ++_useCounter;
            probe = new CachedProbe(
                entry.Width, entry.Height, entry.Fps, entry.Duration, entry.IsHdr,
                entry.BitDepth);
            return probe.Width > 0 && probe.Height > 0 && probe.Fps > 0;
        }
    }

    public static void Store(
        string path, int width, int height, double fps, double duration, bool isHdr,
        int bitDepth)
    {
        if (string.IsNullOrWhiteSpace(path) || width <= 0 || height <= 0 || fps <= 0)
            return;

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return;

            lock (Gate)
            {
                var entries = Load();
                entries[Key(path)] = new Entry
                {
                    Length = info.Length,
                    LastWriteTicks = info.LastWriteTimeUtc.Ticks,
                    Width = width,
                    Height = height,
                    Fps = fps,
                    Duration = duration,
                    IsHdr = isHdr,
                    BitDepth = bitDepth,
                    Used = ++_useCounter
                };

                if (entries.Count > MaxEntries)
                {
                    foreach (var stale in entries
                                 .OrderBy(pair => pair.Value.Used)
                                 .Take(entries.Count - MaxEntries)
                                 .Select(pair => pair.Key)
                                 .ToList())
                    {
                        entries.Remove(stale);
                    }
                }

                Save(entries);
            }
        }
        catch
        {
            // A cache that cannot be written must never affect playback.
        }
    }

    private static string Key(string path) => path.Trim();

    private static Dictionary<string, Entry> Load()
    {
        if (_entries is not null)
            return _entries;

        try
        {
            if (File.Exists(CachePath))
            {
                var json = File.ReadAllText(CachePath);
                _entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(json)
                           ?? new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                _entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch
        {
            _entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        }

        return _entries;
    }

    private static void Save(Dictionary<string, Entry> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(entries));
        }
        catch
        {
            // Best-effort persistence; the in-memory map still works this run.
        }
    }

    private sealed class Entry
    {
        public long Length { get; set; }
        public long LastWriteTicks { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double Fps { get; set; }
        public double Duration { get; set; }
        public bool IsHdr { get; set; }
        public int BitDepth { get; set; }
        public long Used { get; set; }
    }
}
