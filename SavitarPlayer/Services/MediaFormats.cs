using System.IO;

namespace SavitarPlayer.Services;

/// <summary>
/// File extensions and open-dialog filters. The list mirrors VLC's common
/// container and codec set; whether a file actually plays is still decided by
/// the bundled mpv/FFmpeg build.
/// </summary>
public static class MediaFormats
{
    public static readonly string[] VideoExtensions =
    {
        ".3g2", ".3gp", ".3gp2", ".3gpp", ".amv", ".asf", ".avi", ".divx",
        ".dv", ".f4v", ".flv", ".gvi", ".gxf", ".ifo", ".iso", ".m1v", ".m2v",
        ".m2ts", ".m4v", ".mkv", ".mov", ".mp2", ".mp2v", ".mpe", ".mpeg",
        ".mp4", ".mp4v", ".mpg4",
        ".mpeg1", ".mpeg2", ".mpeg4", ".mpg", ".mpv2", ".mts", ".mxf", ".mxg",
        ".nsv", ".nuv", ".ogm", ".ogv", ".ogx", ".ps", ".rec", ".rm", ".rmvb",
        ".tod", ".ts", ".tts", ".vob", ".vro", ".webm", ".wmv", ".wtv", ".xesc"
    };

    public static readonly string[] AudioExtensions =
    {
        ".a52", ".aac", ".ac3", ".adt", ".adts", ".aif", ".aifc", ".aiff",
        ".alac", ".amr", ".aob", ".ape", ".au", ".caf", ".dts", ".flac",
        ".it", ".m4a", ".m4b", ".m4p", ".mka", ".mlp", ".mod", ".mp1", ".mp3",
        ".mpa", ".mpc", ".mpga", ".oga", ".ogg", ".oma", ".opus", ".ra",
        ".s3m", ".sid", ".spx", ".tta", ".voc", ".vqf", ".wav", ".wma", ".wv",
        ".xa", ".xm"
    };

    /// <summary>
    /// Stills. These never go to mpv: the player opens them in photo mode, so
    /// only what the WPF image decoder can read is listed.
    /// </summary>
    public static readonly string[] ImageExtensions =
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".gif", ".webp",
        ".tif", ".tiff"
    };

    public static readonly string[] SubtitleExtensions =
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub", ".sup", ".idx", ".smi",
        ".sami", ".txt", ".ttml", ".dfxp", ".mpl2", ".pjs", ".stl", ".usf", ".rt"
    };

    public static readonly string[] PlaylistExtensions =
    {
        ".m3u", ".m3u8", ".pls", ".xspf", ".cue"
    };

    public static string OpenFileFilter { get; } = BuildOpenFilter();

    /// <summary>
    /// Default open-dialog filter: video files only, so audio/subtitle-only
    /// picks are never offered by default.
    /// </summary>
    public static string OpenVideoFilter { get; } = BuildOpenVideoFilter();

    public static string SubtitleFileFilter { get; } = BuildSubtitleFilter();

    public static IReadOnlyList<string> AssociationExtensions { get; } = BuildAssociations();

    public static bool IsSubtitle(string path)
        => HasExtension(path, SubtitleExtensions);

    /// <summary>An audio-only file, which can be added to a playing video as a track.</summary>
    public static bool IsAudio(string path)
        => HasExtension(path, AudioExtensions);

    public static bool IsImage(string path)
        => HasExtension(path, ImageExtensions);

    public static bool IsPlaylist(string path)
        => HasExtension(path, PlaylistExtensions);

    /// <summary>
    /// Schemes that are opened as a stream rather than a path. mpv's own
    /// demuxers decide what plays inside; this only answers "is this a path on
    /// this disk, or somewhere else".
    /// </summary>
    private static readonly string[] NetworkSchemes =
    [
        "http://", "https://", "rtsp://", "rtsps://", "rtmp://", "rtmps://",
        "udp://", "tcp://", "ftp://"
    ];

    public static bool IsNetworkUrl(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var trimmed = path.AsSpan().Trim();
        foreach (var scheme in NetworkSchemes)
        {
            if (trimmed.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// A link to a video site's page rather than to a stream. A page only plays when
    /// something extracts the stream behind it, and the player deliberately carries
    /// no extractor, no cookie or header injection and no scraper - so the card says
    /// what the link is instead of handing mpv a web page and reporting its generic
    /// "unknown error". The table below names page hosts only: no address is ever
    /// derived from it, and a URL that already ends at a media or manifest file is
    /// never refused, so a direct file hosted on one of these domains still opens.
    /// </summary>
    public static bool IsPageLink(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;

        var path = uri.AbsolutePath;
        if (HasExtension(path, StreamExtensions) || IsMedia(path))
            return false;

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
            host = host[4..];

        return PageHosts.Any(page => host == page ||
                                     host.EndsWith("." + page, StringComparison.Ordinal));
    }

    /// <summary>A URL ending in one of these is a manifest, so it is a stream.</summary>
    private static readonly string[] StreamExtensions = [".m3u8", ".mpd", ".ism", ".f4m"];

    /// <summary>The domains whose addresses are pages: watch pages, clip pages, tracks.</summary>
    private static readonly string[] PageHosts =
    [
        "youtube.com", "youtu.be", "youtube-nocookie.com", "vimeo.com",
        "dailymotion.com", "twitch.tv", "tiktok.com", "instagram.com",
        "facebook.com", "x.com", "twitter.com", "bilibili.com", "rumble.com",
        "odysee.com", "soundcloud.com"
    ];

    public static bool IsMedia(string path)
        => HasExtension(path, VideoExtensions) ||
           HasExtension(path, AudioExtensions) ||
           HasExtension(path, PlaylistExtensions) ||
           HasExtension(path, ImageExtensions);

    private static bool HasExtension(string path, string[] extensions)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extension = Path.GetExtension(path);
        return extensions.Any(item => string.Equals(item, extension, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildOpenFilter()
    {
        static string Pattern(IEnumerable<string> extensions)
            => string.Join(';', extensions.Select(extension => "*" + extension));

        var all = VideoExtensions.Concat(AudioExtensions).Concat(PlaylistExtensions)
            .Concat(ImageExtensions);
        return string.Join("|", new[]
        {
            "All supported media", Pattern(all),
            "Video files", Pattern(VideoExtensions),
            "Images", Pattern(ImageExtensions),
            "Audio files", Pattern(AudioExtensions),
            "Playlists", Pattern(PlaylistExtensions),
            "Subtitle files", Pattern(SubtitleExtensions),
            "All files", "*.*"
        });
    }

    private static string BuildOpenVideoFilter()
        => "Video files|" + string.Join(';', VideoExtensions.Select(extension => "*" + extension)) +
           "|All files|*.*";

    private static string BuildSubtitleFilter()
        => "Subtitle files|" +
           string.Join(';', SubtitleExtensions.Select(extension => "*" + extension)) +
           "|All files|*.*";

    private static IReadOnlyList<string> BuildAssociations()
        => VideoExtensions.Concat(AudioExtensions).Concat(PlaylistExtensions)
            .Concat(ImageExtensions)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
