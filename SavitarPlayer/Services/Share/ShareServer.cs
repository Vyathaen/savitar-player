using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SavitarPlayer.Services.Share;

/// <summary>
/// Serves the file that is playing to the LAN and announces the share over UDP.
///
/// Deliberately a small hand-rolled HTTP/1.1 server on a <see cref="TcpListener"/>:
/// <c>HttpListener</c> needs a URL ACL reservation for a non-loopback prefix,
/// which would ask the user to run netsh before the button works. One file, one
/// connection per request, byte ranges because mpv seeks with them.
/// </summary>
public sealed class ShareServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly TcpListener _listener;
    private readonly UdpClient _announcer;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _path;
    private readonly string _hostName;
    private readonly ShareMeta _meta;
    private readonly ConcurrentDictionary<string, Registration> _registrations = new();
    private readonly object _timelineGate = new();
    private readonly Task _acceptTask;
    private readonly Task _announceTask;
    private readonly Task _pruneTask;
    private ShareTimeline _timeline = new(0, true, 1, DateTime.UtcNow);
    private double _requiredDelay;

    private sealed record Registration(double Delay, DateTime Seen);

    public int Port { get; }

    public string LanAddress { get; }

    public string Address => $"http://{LanAddress}:{Port}";

    public string LoopbackAddress => $"http://127.0.0.1:{Port}";

    /// <summary>Viewers that registered within the last few seconds.</summary>
    public int Viewers => ClientCount;

    /// <summary>Largest delay a connected viewer asked for, in seconds. The
    /// host adds it to its own audio so its speakers match the viewer's
    /// delayed picture.</summary>
    public double RequiredDelay => Volatile.Read(ref _requiredDelay);

    public event Action<double>? DelayChanged;

    /// <summary>A viewer's play/pause command, as sent to /control. Raised on
    /// the request thread; the host marshals it to its own UI thread so one
    /// transport drives every PC in the share.</summary>
    public event Action<string>? ControlRequested;

    private ShareServer(TcpListener listener, string path, string hostName, ShareMeta meta)
    {
        _listener = listener;
        _path = path;
        _hostName = hostName;
        _meta = meta;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        LanAddress = FindLanAddress();

        _announcer = new UdpClient { EnableBroadcast = true };
        _acceptTask = AcceptLoopAsync();
        _announceTask = AnnounceLoopAsync();
        _pruneTask = PruneLoopAsync();
    }

    public static ShareServer Start(string path, string hostName, ShareMeta meta)
    {
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        return new ShareServer(listener, path, hostName, meta);
    }

    /// <summary>Moves the published clock to the host's current position. The
    /// host samples this a few times a second; viewers extrapolate from it.</summary>
    public void Anchor(double position, bool paused, double speed)
    {
        lock (_timelineGate)
                            _timeline = new(Math.Max(0, position), paused, Math.Clamp(speed, 0.25, 4.0), DateTime.UtcNow);
    }

    private ShareState Snapshot()
    {
        ShareTimeline timeline;
        lock (_timelineGate)
            timeline = _timeline;

        var position = Math.Clamp(timeline.PositionAt(DateTime.UtcNow), 0,
                                  _meta.Duration > 0.05 ? _meta.Duration : double.MaxValue);
        return new ShareState(
            _hostName, _meta.FileName, _meta.Duration, position, timeline.Paused,
            timeline.Speed, _meta.Width, _meta.Height, _meta.Fps, _meta.IsHdr,
            _meta.BitrateMbps, RequiredDelay, ClientCount);
    }

    private int ClientCount
    {
        get
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(8);
            return _registrations.Count(pair => pair.Value.Seen >= cutoff);
        }
    }

    private async Task AcceptLoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = HandleAsync(client).ContinueWith(
                _ => { },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            try
            {
                var head = await ReadHeadAsync(stream).ConfigureAwait(false);
                if (head is null)
                    return;

                var lines = head.Split("\r\n", StringSplitOptions.None);
                var requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2)
                {
                    await WriteTextAsync(stream, 400, "Bad Request", "bad request").ConfigureAwait(false);
                    return;
                }

                var method = requestLine[0];
                var target = requestLine[1];
                var path = target;
                var query = string.Empty;
                var question = target.IndexOf('?');
                if (question >= 0)
                {
                    path = target[..question];
                    query = target[(question + 1)..];
                }

                if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                {
                    var uri = new Uri(path, UriKind.Absolute);
                    path = uri.AbsolutePath;
                }

                var rangeHeader = lines
                    .Skip(1)
                    .Select(line => line.Split(':', 2))
                    .Where(parts => parts.Length == 2)
                    .FirstOrDefault(parts => parts[0].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase))
                    is { } rangeParts ? rangeParts[1].Trim() : null;

                var queryMap = ParseQuery(query);

                switch (path.ToLowerInvariant())
                {
                    case "/" or "/index.html":
                        await WriteTextAsync(stream, 200, "OK", "<html><body><h1>Savitar Player share</h1><p>" +
                            WebUtility.HtmlEncode(_meta.FileName) + "</p></body></html>", "text/html; charset=utf-8")
                            .ConfigureAwait(false);
                        return;

                    case "/share":
                        await WriteJsonAsync(stream, Snapshot()).ConfigureAwait(false);
                        return;

                    case "/ping":
                        await WriteTextAsync(stream, 200, "OK", "ok").ConfigureAwait(false);
                        return;

                    case "/register":
                        Register(queryMap);
                        await WriteTextAsync(stream, 200, "OK",
                            RequiredDelay.ToString("0.###", CultureInfo.InvariantCulture)).ConfigureAwait(false);
                        return;

                    case "/leave":
                        Leave(queryMap);
                        await WriteTextAsync(stream, 200, "OK", "ok").ConfigureAwait(false);
                        return;

                    case "/control":
                        // Pause and play belong to the host: a viewer's button
                        // asks it to move, and every viewer follows the state it
                        // publishes afterwards. A bare request toggles.
                        var action = queryMap.TryGetValue("action", out var requested)
                            ? requested.Trim().ToLowerInvariant()
                            : "toggle";
                        ControlRequested?.Invoke(action);
                        await WriteTextAsync(stream, 200, "OK", "ok").ConfigureAwait(false);
                        return;

                    default:
                        if (path.StartsWith("/media", StringComparison.OrdinalIgnoreCase) && method is "GET" or "HEAD")
                        {
                            await ServeMediaAsync(stream, method == "HEAD", rangeHeader).ConfigureAwait(false);
                            return;
                        }

                        await WriteTextAsync(stream, 404, "Not Found", "not found").ConfigureAwait(false);
                        return;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // The viewer closed the connection; nothing to answer.
            }
            catch (Exception)
            {
                try
                {
                    await WriteTextAsync(stream, 500, "Internal Server Error", "share error").ConfigureAwait(false);
                }
                catch
                {
                    // Best effort.
                }
            }
        }
    }

    private void Register(IReadOnlyDictionary<string, string> query)
    {
        var id = query.TryGetValue("id", out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : "default";
        if (!query.TryGetValue("delay", out var raw) ||
            !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var delay))
            delay = 0;
        delay = Math.Clamp(delay, 0, ShareRules.MaxDelaySeconds);
        _registrations[id] = new Registration(delay, DateTime.UtcNow);
        RecomputeDelay();
    }

    private void Leave(IReadOnlyDictionary<string, string> query)
    {
        if (query.TryGetValue("id", out var id))
            _registrations.TryRemove(id, out _);
        else
            _registrations.Clear();
        RecomputeDelay();
    }

    private void RecomputeDelay()
    {
        var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(8);
        var largest = 0.0;
        foreach (var registration in _registrations)
        {
            if (registration.Value.Seen < cutoff)
                continue;
            largest = Math.Max(largest, registration.Value.Delay);
        }

        largest = Math.Round(largest, 3);
        var previous = Interlocked.Exchange(ref _requiredDelay, largest);
        if (Math.Abs(previous - largest) >= 0.005)
            DelayChanged?.Invoke(largest);
    }

    private async Task ServeMediaAsync(NetworkStream stream, bool headOnly, string? rangeHeader)
    {
        long length;
        await using var file = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        length = file.Length;

        var partial = HttpRange.TryParse(rangeHeader, length, out var start, out var end);
        if (rangeHeader is not null && !partial)
        {
            var refused = Encoding.ASCII.GetBytes(
                "HTTP/1.1 416 Range Not Satisfiable\r\n" +
                $"Content-Range: bytes */{length}\r\n" +
                "Content-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(refused).ConfigureAwait(false);
            return;
        }

        if (!partial)
        {
            start = 0;
            end = length - 1;
        }

        var count = end - start + 1;
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {(partial ? "206 Partial Content" : "200 OK")}\r\n" +
            $"Content-Type: {ContentType(_meta.FileName)}\r\n" +
            $"Content-Length: {count}\r\n" +
            $"Accept-Ranges: bytes\r\n" +
            (partial ? $"Content-Range: bytes {start}-{end}/{length}\r\n" : string.Empty) +
            "Cache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header).ConfigureAwait(false);
        if (headOnly)
            return;

        file.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[128 * 1024];
        var remaining = count;
        while (remaining > 0)
        {
            var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)))
                .ConfigureAwait(false);
            if (read <= 0)
                break;
            await stream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            remaining -= read;
        }
    }

    private static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" or ".mov" => "video/mp4",
        ".mkv" => "video/x-matroska",
        ".webm" => "video/webm",
        ".avi" => "video/x-msvideo",
        ".ts" or ".m2ts" => "video/mp2t",
        ".m4a" or ".aac" => "audio/mp4",
        ".mp3" => "audio/mpeg",
        ".flac" => "audio/flac",
        ".wav" => "audio/wav",
        _ => "application/octet-stream"
    };

    private static async Task<string?> ReadHeadAsync(NetworkStream stream)
    {
        var buffer = new byte[4096];
        using var accumulated = new MemoryStream();
        while (accumulated.Length < 32 * 1024)
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read <= 0)
                return null;
            accumulated.Write(buffer, 0, read);
            var text = Encoding.Latin1.GetString(accumulated.GetBuffer(), 0, (int)accumulated.Length);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                return text;
        }

        return null;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals < 0)
                map[Uri.UnescapeDataString(pair)] = string.Empty;
            else
                map[Uri.UnescapeDataString(pair[..equals])] = Uri.UnescapeDataString(pair[(equals + 1)..]);
        }

        return map;
    }

    private static Task WriteJsonAsync(NetworkStream stream, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        return WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8", bytes);
    }

    private static Task WriteTextAsync(NetworkStream stream, int code, string reason, string text,
        string contentType = "text/plain; charset=utf-8")
        => WriteRawAsync(stream, code, reason, contentType, Encoding.UTF8.GetBytes(text));

    private static async Task WriteRawAsync(NetworkStream stream, int code, string reason,
        string contentType, byte[] body)
    {
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {code} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body).ConfigureAwait(false);
    }

    private async Task AnnounceLoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var state = Snapshot();
                var payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    state.Name,
                    state.FileName,
                    state.Duration,
                    state.Position,
                    state.Paused,
                    state.Width,
                    state.Height,
                    state.Fps,
                    state.IsHdr,
                    state.BitrateMbps,
                    state.Delay,
                    Port
                }, Json);

                await _announcer.SendAsync(payload, new IPEndPoint(IPAddress.Broadcast, ShareRules.DiscoveryPort), token)
                    .ConfigureAwait(false);

                // A viewer on this same machine still needs to see the share
                // (broadcast delivery is not guaranteed to loop back), and it
                // makes the feature testable without a second PC.
                try
                {
                    await _announcer.SendAsync(payload, new IPEndPoint(IPAddress.Loopback, ShareRules.DiscoveryPort), token)
                        .ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // No loopback listener; the LAN broadcast already went out.
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                // A transient adapter change; the next announcement retries.
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task PruneLoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(8);
            foreach (var pair in _registrations)
            {
                if (pair.Value.Seen < cutoff)
                    _registrations.TryRemove(pair.Key, out _);
            }

            RecomputeDelay();
        }
    }

    private static string FindLanAddress()
    {
        try
        {
            var addresses = Dns.GetHostAddresses(Dns.GetHostName());
            var ipv4 = addresses.FirstOrDefault(address =>
                address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
            if (ipv4 is not null)
                return ipv4.ToString();

            // A machine with no resolved name (some VPN setups) still has a
            // default route; the outbound probe picks the adapter it would use.
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 9));
            return ((IPEndPoint)probe.LocalEndPoint!).Address.ToString();
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _announcer.Dispose(); } catch { }

        foreach (var task in new[] { _acceptTask, _announceTask, _pruneTask })
        {
            try { await task.ConfigureAwait(false); } catch { }
        }

        _cts.Dispose();
    }
}
