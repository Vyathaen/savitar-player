using System.Globalization;

namespace SavitarPlayer.Services.Share;

/// <summary>
/// A host's playback clock, sampled once and advanced by wall time afterwards.
/// Every viewer measures its target against this clock, so a state poll every
/// second or two still lands within a frame of the host's picture.
/// </summary>
public sealed record ShareTimeline(double Position, bool Paused, double Speed, DateTime SampledAtUtc)
{
    public double PositionAt(DateTime utc)
    {
        if (Paused)
            return Position;
        var elapsed = Math.Max(0, (utc - SampledAtUtc).TotalSeconds);
        return Position + elapsed * (Speed > 0.01 ? Speed : 1.0);
    }
}

/// <summary>What a host publishes about itself and the file it is playing.</summary>
public sealed record ShareState(
    string Name,
    string FileName,
    double Duration,
    double Position,
    bool Paused,
    double Speed,
    int Width,
    int Height,
    double Fps,
    bool IsHdr,
    double BitrateMbps,
    double Delay,
    int Clients)
{
    public ShareTimeline ToTimeline(DateTime utc) => new(Position, Paused, Speed, utc);
}

/// <summary>One host found on the LAN, as its discovery broadcast described it.</summary>
public sealed record DiscoveredShare(
    string Name,
    string FileName,
    string Host,
    int Port,
    double Duration,
    double Position,
    bool Paused,
    int Width,
    int Height,
    double Fps,
    bool IsHdr,
    double BitrateMbps,
    double Delay)
{
    public string Address => $"http://{Host}:{Port}";
    public string Key => $"{Host}:{Port}";
}

/// <summary>Descriptive metadata a host hands out with every share.</summary>
public sealed record ShareMeta(
    string FileName,
    double Duration,
    int Width,
    int Height,
    double Fps,
    bool IsHdr,
    double BitrateMbps = 0);

/// <summary>One entry in the viewer's buffer choice: the cushion its picture
/// sits behind the host's clock, and therefore the offset the host puts on its
/// own audio.</summary>
public sealed record ShareBufferChoice(string Label, double Seconds)
{
    /// <summary>The label, not the record. A control template that presents
    /// <c>SelectionBoxItem</c> without its template renders the item's string,
    /// which is how the Buffer box came to read "ShareBufferChoice { Low ..."
    /// while the drop-down itself was right (0.60.28).</summary>
    public override string ToString() => Label;
}

/// <summary>
/// The arithmetic the share feature is built on. Kept separate from sockets so
/// the rules are checkable without a network: one timeline, one delay budget,
/// one range parser.
/// </summary>
public static class ShareRules
{
    public const int DiscoveryPort = 47830;

    /// <summary>The shipped buffer is the wide one: a viewer whose own chain is
    /// heavy - a 4K Quality generator, an old PC - is the case the cushion
    /// exists for, and it settles the open in fewer seeks. The low entry is one
    /// drop-down away for a viewer that wants to sit as close to the host as the
    /// clamp allows (0.01 shipped until 0.60.29, 0.60 from 0.60.30).</summary>
    public const double DefaultBufferSeconds = 0.60;

    public const double MinDelaySeconds = 0.01;
    public const double MaxDelaySeconds = 2.0;

    /// <summary>How far a viewer may drift before it seeks back onto the clock.</summary>
    public const double ResyncThresholdSeconds = 0.5;

    /// <summary>Largest seek time the lead will ever compensate for.</summary>
    public const double MaxSeekLeadSeconds = 3.0;

    /// <summary>
    /// Where a resync seek must go: past the clock by how long the seek takes.
    /// An exact seek at 4K with a generator in the chain rebuilds the filter and
    /// lands a second or more after it is asked, so a seek aimed at the clock as
    /// it stands arrives that far behind - and the next poll measures the same
    /// lag and seeks again.
    /// </summary>
    public static double SeekDestination(
        double targetSeconds, double leadSeconds, double durationSeconds)
    {
        var destination = Math.Max(0, targetSeconds) + Math.Clamp(leadSeconds, 0, MaxSeekLeadSeconds);
        return durationSeconds > 0.05
            ? Math.Clamp(destination, 0, durationSeconds)
            : destination;
    }

    /// <summary>
    /// Running estimate of how long this viewer's seeks take, weighted to the
    /// latest one so a machine that slows down is followed, and ignoring a value
    /// outside the range a seek can plausibly take.
    /// </summary>
    public static double NextSeekLead(double previousLead, double elapsedSeconds)
    {
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.02 || elapsedSeconds >= 3.5)
            return Math.Clamp(previousLead, 0, MaxSeekLeadSeconds);

        return Math.Clamp(previousLead * 0.4 + elapsedSeconds * 0.6, 0, MaxSeekLeadSeconds);
    }

    /// <summary>Drift small enough to ignore: frame timing alone puts the
    /// measured position a few tens of milliseconds off the extrapolated one.</summary>
    public const double CatchUpThresholdSeconds = 0.04;

    /// <summary>The buffer choices the viewer's panel offers, cheapest first.</summary>
    public static readonly IReadOnlyList<ShareBufferChoice> BufferChoices = new[]
    {
        new ShareBufferChoice("Low latency · 0.01 s", MinDelaySeconds),
        new ShareBufferChoice("Smooth · 0.60 s", 0.60)
    };

    /// <summary>A stored buffer from before the choices were trimmed (0.10,
    /// 0.25) lands on the nearest one that still exists, so the box and the
    /// delay it quotes cannot disagree with what was saved.</summary>
    public static double SnapToBufferChoice(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
            return DefaultBufferSeconds;

        var clamped = Math.Clamp(seconds, MinDelaySeconds, MaxDelaySeconds);
        var nearest = BufferChoices[0];
        foreach (var choice in BufferChoices)
        {
            if (Math.Abs(choice.Seconds - clamped) < Math.Abs(nearest.Seconds - clamped))
                nearest = choice;
        }

        return nearest.Seconds;
    }

    /// <summary>The most the host will put on its own sound. Audio running late
    /// reads as a lip-sync error somewhere above ~45 ms, so a compensation under
    /// the floor's own order of magnitude is invisible and worth taking (both
    /// rooms hear one moment), while the wide buffer's 0.6 s is not - there each
    /// room keeps its own lip sync and the viewer simply sits that far behind
    /// (0.60.31).</summary>
    public const double HostAudioCompensationMaxSeconds = 0.05;

    /// <summary>What the host actually adds to its own <c>audio-delay</c> for a
    /// viewer registered at <paramref name="delaySeconds"/>: the delay itself
    /// while it is inaudible, nothing beyond that.</summary>
    public static double HostAudioCompensation(double delaySeconds)
    {
        if (!double.IsFinite(delaySeconds) || delaySeconds <= 0)
            return 0;

        return delaySeconds <= HostAudioCompensationMaxSeconds ? delaySeconds : 0;
    }

    /// <summary>Round trip plus the chosen buffer, clamped to the floor and the
    /// ceiling the panel offers.</summary>
    public static double CompensatedDelay(double roundTripSeconds, double bufferSeconds = DefaultBufferSeconds)
        => Math.Clamp(Math.Round(roundTripSeconds + Math.Clamp(bufferSeconds, MinDelaySeconds, MaxDelaySeconds), 2),
                      MinDelaySeconds, MaxDelaySeconds);

    /// <summary>Where the viewer's picture should be when its host's is at
    /// <see cref="ShareTimeline"/> and the host delays its audio by
    /// <paramref name="delaySeconds"/>.</summary>
    public static double SyncTarget(ShareTimeline timeline, DateTime nowUtc, double delaySeconds)
        => Math.Max(0, timeline.PositionAt(nowUtc) - Math.Max(0, delaySeconds));

    public static bool NeedsResync(double clientPosition, double targetSeconds, bool paused)
        => !paused && Math.Abs(clientPosition - targetSeconds) > ResyncThresholdSeconds;

    /// <summary>
    /// Playback speed that walks a viewer back onto the host's clock without a
    /// seek: positive drift means the viewer is ahead, so it runs slower.
    /// Returns the base speed inside the dead band and past the resync
    /// threshold, where the seek is the right correction. The nudge is at most
    /// 10 %, which the audio output absorbs with pitch correction on.
    /// </summary>
    public static double CatchUpSpeed(double driftSeconds, double baseSpeed = 1.0)
    {
        var speed = Math.Clamp(baseSpeed, 0.25, 4.0);
        if (!double.IsFinite(driftSeconds) ||
            Math.Abs(driftSeconds) < CatchUpThresholdSeconds ||
            Math.Abs(driftSeconds) > ResyncThresholdSeconds)
            return speed;

        var span = ResyncThresholdSeconds - CatchUpThresholdSeconds;
        var rate = Math.Clamp(0.04 + 0.06 * (Math.Abs(driftSeconds) - CatchUpThresholdSeconds) / span,
                              0.03, 0.10);
        var factor = driftSeconds > 0 ? 1 - rate : 1 + rate;
        return Math.Clamp(speed * factor, 0.25, 4.0);
    }

    public static string FormatClock(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            seconds = 0;
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{span.Minutes}:{span.Seconds:00}");
    }
}

/// <summary>One HTTP byte range, parsed generously enough for what mpv sends
/// (<c>bytes=a-b</c>, <c>bytes=a-</c>, <c>bytes=-n</c>).</summary>
public static class HttpRange
{
    public static bool TryParse(string? header, long total, out long start, out long end)
    {
        start = 0;
        end = total > 0 ? total - 1 : 0;
        if (total <= 0 || string.IsNullOrWhiteSpace(header))
            return false;

        var value = header.Trim();
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return false;
        var spec = value[6..].Split(',')[0].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0)
            return false;

        var left = spec[..dash].Trim();
        var right = spec[(dash + 1)..].Trim();

        if (left.Length == 0)
        {
            if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0)
                return false;
            suffix = Math.Min(suffix, total);
            start = total - suffix;
            end = total - 1;
            return true;
        }

        if (!long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out start) ||
            start < 0 || start >= total)
            return false;

        if (right.Length == 0)
        {
            end = total - 1;
            return true;
        }

        if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end < start)
            return false;
        end = Math.Min(end, total - 1);
        return true;
    }
}
