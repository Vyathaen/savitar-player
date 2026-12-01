using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SavitarPlayer.Services;

/// <summary>
/// Caches and de-duplicates the timeline waveform profile. Two callers for the
/// same file share one pass instead of starting two decodes - a duplicate pass
/// doubles the disk read, and on a hard disk that is the entire cost of the
/// feature. Cached per file (path + length + last-write time), so reopening a
/// file is instant.
/// </summary>
public static class WaveformService
{
    private static readonly ConcurrentDictionary<string, double[]> _cache = new();

    // Lazy<T> makes only one caller per file start the decode. The entry is
    // removed only once the shared task has actually settled, so a caller that
    // walks away (the user opened another file) cannot make the next caller
    // start a second decode of the same film.
    private static readonly ConcurrentDictionary<string, Lazy<Task<double[]>>> _inflight = new();

    /// <summary>Generates the peak array for the whole file at
    /// <see cref="VideoTrimService.WaveformBucketCount"/> buckets, reusing a
    /// cached profile when the file is unchanged and joining an in-flight pass
    /// when one is already running. <paramref name="progress"/> receives
    /// partial profiles as samples complete (only for the caller that started
    /// the pass; joiners take the finished array, which arrives shortly).</summary>
    public static Task<double[]> GeneratePeaksAsync(
        string path,
        double durationSeconds,
        IProgress<double[]>? progress = null,
        CancellationToken ct = default)
    {
        var key = CacheKey(path);
        if (key is not null && _cache.TryGetValue(key, out var cached))
        {
            progress?.Report(cached);
            return Task.FromResult(cached);
        }

        // A path that cannot be stat'ed (a network path that just dropped, for
        // example) skips the cache rather than failing outright.
        if (key is null)
            return VideoTrimService.GeneratePeaksAsync(path, durationSeconds, progress, ct);

        var lazy = _inflight.GetOrAdd(key, k => new Lazy<Task<double[]>>(
            () => LoadAsync(path, durationSeconds, k, progress),
            LazyThreadSafetyMode.ExecutionAndPublication));
        return AwaitAndCleanupAsync(lazy, key, ct);
    }

    private static async Task<double[]> AwaitAndCleanupAsync(
        Lazy<Task<double[]>> lazy,
        string key,
        CancellationToken ct)
    {
        try
        {
            // WaitAsync stops *this* caller waiting when it is no longer
            // interested; the shared pass keeps running and still lands in the
            // cache for the next open.
            return await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (lazy.IsValueCreated && lazy.Value.IsCompleted)
                _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<double[]>>>(key, lazy));
        }
    }

    private static async Task<double[]> LoadAsync(
        string path,
        double durationSeconds,
        string key,
        IProgress<double[]>? progress)
    {
        // CancellationToken.None on purpose: this task is shared, so one
        // caller losing interest must not abort the work the others are
        // waiting for.
        var peaks = await VideoTrimService
            .GeneratePeaksAsync(path, durationSeconds, progress, CancellationToken.None)
            .ConfigureAwait(false);
        _cache[key] = peaks;
        return peaks;
    }

    // Detail windows are requested while a trim border is dragged, so a handful
    // is kept: dragging back over the same few seconds is then instant instead
    // of spawning ffmpeg again for every pass.
    private static readonly ConcurrentDictionary<string, double[]> _rangeCache = new();

    /// <summary>Peak profile for one short window, decoded at full detail. Used
    /// by the magnified trim view, where the film-wide profile's buckets are
    /// minutes apart and could not show where a cut lands.</summary>
    public static async Task<double[]> GenerateRangePeaksAsync(
        string path,
        double startSeconds,
        double lengthSeconds,
        int buckets = VideoTrimService.WaveformBucketCount,
        CancellationToken ct = default)
    {
        var identity = CacheKey(path);
        var key = identity is null
            ? null
            : FormattableString.Invariant($"{identity}|{startSeconds:0.###}|{lengthSeconds:0.###}|{buckets}");

        if (key is not null && _rangeCache.TryGetValue(key, out var cached))
            return cached;

        var peaks = await VideoTrimService
            .GenerateRangePeaksAsync(path, startSeconds, lengthSeconds, buckets, ct)
            .ConfigureAwait(false);

        if (key is not null)
        {
            if (_rangeCache.Count >= 24)
                _rangeCache.Clear();
            _rangeCache[key] = peaks;
        }

        return peaks;
    }

    private static string? CacheKey(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return string.Join("|", info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch
        {
            return null;
        }
    }
}
