using System.IO;

namespace SavitarPlayer.Services;

/// <summary>
/// What a network source is called. A stream address names itself in its last
/// path segment, but some CDNs address a manifest as a dot-name with no stem at
/// all - `…/live.isml/.m3u8` - and that segment is nothing but an extension, so
/// the host is what is left (`SuggestTrimOutput` wrote `.m3u8_clip.mkv` and the
/// title bar read `.m3u8`, 2026-11-30).
///
/// One rule, two audiences. A file name keeps only letters, digits, `-` and `_`,
/// because it is written to disk beside the film; the interface keeps the dots
/// as well, because the host is a machine's name and `demo.unified-streaming.com`
/// is how it reads - stripping them for the title bar made it
/// `demounifiedstreamingcom` (2026-11-30).
/// </summary>
public static class StreamNaming
{
    /// <summary>The stream's name for the interface: the manifest's own stem, or
    /// the host when the address carries no usable one. Dots survive.</summary>
    public static string Title(string url) => Name(url, keepDots: true);

    /// <summary>The stream's name for a file written beside the player: the same
    /// stem or host, reduced to characters a file name can hold.</summary>
    public static string FileStem(string url) => Name(url, keepDots: false);

    private static string Name(string url, bool keepDots)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "stream";

        var stem = string.Empty;
        var host = string.Empty;
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            host = uri.Host;
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                // The path is escaped, so a segment can be `Sequence%2001.mp4`.
                stem = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(segments[^1]));
            }

            // A stem that is nothing but a dot and an extension is no stem: the
            // frame the name came from would answer `.m3u8` itself.
            if (stem.StartsWith('.'))
                stem = string.Empty;
        }

        var name = string.IsNullOrWhiteSpace(stem) || stem is "." or ".." ? host : stem;
        var kept = Clean(name, keepDots);
        return kept.Length > 60 ? kept[..60] : kept;
    }

    private static string Clean(string text, bool keepDots)
    {
        var kept = new string(text
            .Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' || (keepDots && c is '.'))
            .ToArray()
            .Trim('.'));

        return kept.Length == 0 ? "stream" : kept;
    }
}
