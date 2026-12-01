namespace SavitarPlayer.Services;

/// <summary>
/// The recogniser's weights. One model, not a ladder of them.
///
/// 0.51.0 shipped four tiers and the card asked which one to fetch. The user's
/// verdict on 0.54.0 was that the top of that ladder is not worth its cost:
/// large-v3-turbo needs most of a gigabyte of memory for a few points of word
/// error fewer, on a player that is decoding a film underneath. base.en is the
/// one kept - 141 MB on disk, 420 MB peak RAM, 147 MB VRAM, 10.5 % word error
/// measured on LibriSpeech test-other, 0.7 s for a 135 s clip on the GPU - so
/// the tier enum, the per-tier resolution and the "which one fits this machine"
/// question are gone (0.55.2). A settings file written by 0.51-0.55 still loads:
/// its <c>AsrTier</c> key is simply not read any more.
///
/// Every number here was measured on one machine (Ryzen 7 7700X, Radeon RX 7900
/// XTX) and is written up in <c>docs/benchmarks/2026-11-25-asr-models.md</c>;
/// VRAM is what the GPU backend reported for base.en itself, not an estimate.
/// </summary>
public static class AsrCatalog
{
    /// <summary>
    /// Where the weights live: the player's own public release repo, beside the
    /// compute packs and the translation model, so every download the player
    /// makes comes from one place that needs no account and holds no token.
    /// </summary>
    public const string UrlRoot =
        "https://github.com/Vyathaen/rife-torch-pack/releases/download/pack-2026-11-25/";

    public static readonly AsrModel Model = new(
        "base.en", "ggml-base.en.bin", 147_964_211L,
        "a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002",
        WordError: 10.5, VramMb: 147, RamMb: 420);

    /// <summary>
    /// Threads the transcription may take: every physical core but one. Measured
    /// at eight threads the recogniser holds all eight physical cores of a 7700X
    /// (7.7-7.9 of 8, 98 % of the machine), so the last one is left alone - the
    /// player still has to decode and draw the film underneath.
    /// </summary>
    public static int ThreadsFor(int logicalCores)
    {
        if (logicalCores <= 1)
            return 1;
        var physical = logicalCores > 2 && logicalCores % 2 == 0 ? logicalCores / 2 : logicalCores;
        return Math.Max(1, physical - 1);
    }

    /// <summary>Megabytes below a gigabyte, one decimal above it.</summary>
    public static string FormatBytes(long bytes)
    {
        const double gb = 1024.0 * 1024.0 * 1024.0;
        const double mb = 1024.0 * 1024.0;
        if (bytes >= gb)
            return $"{bytes / gb:0.00} GB";
        if (bytes >= mb)
            return $"{bytes / mb:0} MB";
        return $"{bytes} bytes";
    }

    /// <summary>
    /// A transfer rate, always in MB/s - "58.3 MB/s", or two decimals below a
    /// megabyte so a slow line still reads as a number rather than "0.0".
    /// </summary>
    public static string RateLabel(double bytesPerSecond)
    {
        var mb = bytesPerSecond / (1024.0 * 1024.0);
        return mb >= 1 ? $"{mb:0.0} MB/s" : $"{mb:0.00} MB/s";
    }
}

/// <summary>
/// The recogniser's weight file: its download size, published SHA-256, measured
/// word error and what it costs in memory - everything the card shows, next to
/// the numbers it came from.
/// </summary>
public sealed record AsrModel(
    string Id,
    string FileName,
    long Bytes,
    string Sha256,
    double WordError,
    int VramMb,
    int RamMb)
{
    public string SizeLabel => AsrCatalog.FormatBytes(Bytes);

    /// <summary>The line under the switch: size, memory, accuracy.</summary>
    public string Detail =>
        $"{SizeLabel} · {AsrCatalog.FormatBytes(VramMb * 1024L * 1024L)} VRAM · " +
        $"{WordError:0.0} % word error";
}
