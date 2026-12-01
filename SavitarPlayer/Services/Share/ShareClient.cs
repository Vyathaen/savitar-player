using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SavitarPlayer.Services.Share;

/// <summary>
/// The viewer side: finds hosts on the LAN, measures the round trip so the
/// host can delay its audio by the right amount, and hands out the HTTP URL
/// mpv plays.
/// </summary>
public sealed class ShareClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly DiscoveredShare _share;
    private readonly HttpClient _http;

    public ShareClient(DiscoveredShare share)
    {
        _share = share;
        _http = new HttpClient
        {
            BaseAddress = new Uri(share.Address),
            Timeout = TimeSpan.FromSeconds(4)
        };
    }

    public string Name => _share.Name;

    public string FileName => _share.FileName;

    /// <summary>Where mpv reads the film. The file name stays in the path so
    /// mpv can pick its demuxer from the extension.</summary>
    public string MediaUrl => $"{_share.Address}/media/{Uri.EscapeDataString(_share.FileName)}";

    public int Port => _share.Port;

    public async Task<ShareState> FetchAsync(CancellationToken cancellationToken = default)
    {
        var json = await _http.GetStringAsync("share", cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ShareState>(json, Json)
               ?? throw new InvalidOperationException("The host returned an empty share state.");
    }

    /// <summary>One round trip, in seconds, for the delay budget.</summary>
    public async Task<double> PingAsync(CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        await _http.GetStringAsync("ping", cancellationToken).ConfigureAwait(false);
        watch.Stop();
        return watch.Elapsed.TotalSeconds;
    }

    /// <summary>Registers this viewer's delay and returns the delay the host
    /// actually applied (the largest reported by any connected viewer).</summary>
    public async Task<double> RegisterAsync(string clientId, double delaySeconds,
        CancellationToken cancellationToken = default)
    {
        var text = await _http.GetStringAsync(
            "register?id=" + Uri.EscapeDataString(clientId) +
            "&delay=" + delaySeconds.ToString("0.###", CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : delaySeconds;
    }

    public async Task LeaveAsync(string clientId)
    {
        try
        {
            await _http.GetStringAsync("leave?id=" + Uri.EscapeDataString(clientId)).ConfigureAwait(false);
        }
        catch
        {
            // The host may already be gone.
        }
    }

    /// <summary>Asks the host to pause or play. The host owns the transport, so
    /// the command goes there and the new state comes back with the next poll;
    /// that is what keeps both rooms on the same frame.</summary>
    public async Task SendControlAsync(string action, CancellationToken cancellationToken = default)
    {
        await _http.GetStringAsync("control?action=" + Uri.EscapeDataString(action), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Listens for host broadcasts for a short window and returns one
    /// entry per host, best (lowest) port first.</summary>
    public static async Task<IReadOnlyList<DiscoveredShare>> DiscoverAsync(
        TimeSpan window, CancellationToken cancellationToken = default)
    {
        using var udp = new UdpClient();
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, ShareRules.DiscoveryPort));

        var found = new Dictionary<string, DiscoveredShare>(StringComparer.OrdinalIgnoreCase);
        var deadline = DateTime.UtcNow + window;
        while (DateTime.UtcNow < deadline)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;

            var receive = udp.ReceiveAsync(cancellationToken).AsTask();
            var finished = await Task.WhenAny(receive, Task.Delay(remaining, cancellationToken))
                .ConfigureAwait(false);
            if (!ReferenceEquals(finished, receive))
                break;

            UdpReceiveResult result;
            try
            {
                result = await receive.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                break;
            }

            try
            {
                var payload = JsonSerializer.Deserialize<DiscoveryPayload>(
                    Encoding.UTF8.GetString(result.Buffer), Json);
                if (payload is null || payload.Port <= 0)
                    continue;

                var host = ((IPEndPoint)result.RemoteEndPoint).Address.ToString();
                // A host that broadcast on its own adapter is also heard on
                // loopback, so the same share arrives twice with two source
                // addresses unless it is keyed by what it serves rather than by
                // where the packet came from. The LAN address wins, because a
                // 127.0.0.1 entry is useless from another PC.
                var key = $"{payload.Name}|{payload.FileName}|{payload.Port}";
                var loopback = IPAddress.TryParse(host, out var source) && IPAddress.IsLoopback(source);
                if (loopback && found.ContainsKey(key))
                    continue;

                var share = new DiscoveredShare(
                    payload.Name, payload.FileName, host, payload.Port,
                    payload.Duration, payload.Position, payload.Paused,
                    payload.Width, payload.Height, payload.Fps, payload.IsHdr,
                    payload.BitrateMbps, payload.Delay);
                found[key] = share;
            }
            catch (JsonException)
            {
                // Not one of ours.
            }
        }

        return found.Values.OrderBy(share => share.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private sealed record DiscoveryPayload(
        string Name,
        string FileName,
        int Port,
        double Duration,
        double Position,
        bool Paused,
        int Width,
        int Height,
        double Fps,
        bool IsHdr,
        double BitrateMbps,
        double Delay);

    public void Dispose() => _http.Dispose();
}
