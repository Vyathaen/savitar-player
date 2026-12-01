using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;

namespace SavitarPlayer.Services;

/// <summary>
/// Fetches one large file over several connections at once.
///
/// The old path was a single GET: 141 MB arrived at about 4.4 MB/s on the machine
/// this was written on, and the 1.8 GB subtitles pack would have needed seven
/// minutes on one socket. HTTP ranges put the same file on six sockets, each
/// writing its own byte range straight into the target, so the download is bounded
/// by the link rather than by one connection's window.
///
/// Correctness never depends on the fast path: a server that ignores ranges, or a
/// range that fails mid-flight, falls back to the single stream.
/// </summary>
public static class PackDownload
{
    /// <summary>Connections a download opens when the host supports ranges.</summary>
    public const int Connections = 6;

    /// <summary>Below this a split costs more than it saves.</summary>
    private const long MinimumSegment = 8L << 20;

    /// <summary>
    /// The byte ranges a download is split into: contiguous, non-overlapping and
    /// covering the file exactly once, last range taking the remainder.
    /// </summary>
    public static IReadOnlyList<(long Offset, long Count)> Plan(long total, int connections)
    {
        if (total <= 0)
            return Array.Empty<(long, long)>();

        var parts = Math.Clamp(connections, 1, 16);
        if (total < MinimumSegment * 2)
            parts = 1;
        else
            parts = (int)Math.Max(1, Math.Min(parts, total / MinimumSegment));

        var per = total / parts;
        var plan = new List<(long Offset, long Count)>(parts);
        for (var i = 0; i < parts; i++)
        {
            var offset = per * i;
            plan.Add((offset, i == parts - 1 ? total - offset : per));
        }

        return plan;
    }

    /// <summary>
    /// Downloads <paramref name="url"/> to <paramref name="target"/>, ranged where
    /// the host allows it and in one stream where it does not. Reports (bytes so
    /// far, bytes total) as the file arrives.
    /// </summary>
    public static async Task DownloadAsync(
        HttpClient http,
        string url,
        string target,
        long expectedBytes,
        TimeSpan stallTimeout,
        IProgress<(long Done, long Total)>? progress,
        CancellationToken cancellationToken = default)
    {
        var length = await ProbeLengthAsync(http, url, expectedBytes, stallTimeout, cancellationToken);
        var plan = Plan(length, Connections);

        if (plan.Count > 1)
        {
            try
            {
                await FetchRangesAsync(http, url, target, length, plan, stallTimeout, progress,
                    cancellationToken);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A host that will not serve ranges, or a range that died, is a
                // reason to use the slow path, not to fail the download.
                AppLog.Write("download: ranges failed, falling back to one stream - " + ex.Message);
                TryDelete(target);
            }
        }

        await FetchSingleAsync(http, url, target, expectedBytes, stallTimeout, progress, cancellationToken);
    }

    /// <summary>
    /// The length the host reports. A 206 answer to a one-byte range carries it in
    /// <c>Content-Range</c>; anything else means the host does not do ranges and
    /// the caller takes the single stream.
    /// </summary>
    private static async Task<long> ProbeLengthAsync(
        HttpClient http,
        string url,
        long expectedBytes,
        TimeSpan stallTimeout,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .WaitAsync(stallTimeout, cancellationToken);

            if (response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentRange?.Length is { } total && total > 0)
                return total;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Write("download: could not probe for ranges - " + ex.Message);
        }

        return expectedBytes;
    }

    private static async Task FetchRangesAsync(
        HttpClient http,
        string url,
        string target,
        long length,
        IReadOnlyList<(long Offset, long Count)> plan,
        TimeSpan stallTimeout,
        IProgress<(long Done, long Total)>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? ".");
        await using (var file = new FileStream(target, FileMode.Create, FileAccess.Write,
                         FileShare.ReadWrite, 1, FileOptions.None))
        {
            file.SetLength(length);
        }

        long done = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = plan.Select(range => Task.Run(async () =>
        {
            using var file = new FileStream(target, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite, 1 << 16, FileOptions.Asynchronous);
            file.Seek(range.Offset, SeekOrigin.Begin);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(range.Offset, range.Offset + range.Count - 1);
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token)
                .WaitAsync(stallTimeout, stop.Token);
            if (response.StatusCode != HttpStatusCode.PartialContent)
                throw new IOException("the host ignored the byte range");

            await using var source = await response.Content.ReadAsStreamAsync(stop.Token);
            var buffer = new byte[256 << 10];
            long wrote = 0;
            long reported = 0;
            while (wrote < range.Count)
            {
                var want = (int)Math.Min(buffer.Length, range.Count - wrote);
                var read = await ReadWithStallAsync(source, buffer, want, stallTimeout, stop.Token);
                if (read <= 0)
                    throw new IOException($"a range stopped at {wrote} of {range.Count} bytes");

                await file.WriteAsync(buffer.AsMemory(0, read), stop.Token);
                wrote += read;
                var total = Interlocked.Add(ref done, read);
                if (wrote - reported >= 4L << 20)
                {
                    reported = wrote;
                    progress?.Report((total, length));
                }
            }

            if (wrote != range.Count)
                throw new IOException($"a range stopped at {wrote} of {range.Count} bytes");
        }, stop.Token)).ToList();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            stop.Cancel();
            throw;
        }

        progress?.Report((length, length));
    }

    private static async Task FetchSingleAsync(
        HttpClient http,
        string url,
        string target,
        long expectedBytes,
        TimeSpan stallTimeout,
        IProgress<(long Done, long Total)>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await http
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .WaitAsync(stallTimeout, cancellationToken);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? expectedBytes;
        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var file = File.Create(target))
        {
            var done = await ComputePackService.CopyWithStallAsync(
                source, file, total, progress, stallTimeout, cancellationToken);
            if (done != total)
                throw new IOException($"download stopped at {done} of {total} bytes");
        }
    }

    /// <summary>One read, cancelled if the host goes quiet for the stall bound.</summary>
    private static async Task<int> ReadWithStallAsync(
        Stream source,
        byte[] buffer,
        int count,
        TimeSpan stallTimeout,
        CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = source.ReadAsync(buffer.AsMemory(0, count), stall.Token).AsTask();
        try
        {
            return await pending.WaitAsync(stallTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            stall.Cancel();
            throw new IOException($"the download stalled for {stallTimeout.TotalSeconds:0} s");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLog.Write("download: could not remove " + path + " - " + ex.Message);
        }
    }
}
