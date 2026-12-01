using System.IO;

namespace SavitarPlayer.Services;

/// <summary>Which encoder a re-encoded clip goes through: the best hardware
/// encoder the machine actually has, or a software encoder.</summary>
public enum ExportAcceleration
{
    Gpu,
    Cpu,
}

/// <summary>The container an exported clip is written into. It decides which
/// codecs may be stored (WebM is AV1/VP9 only, AVI is H.264 only, ...) and
/// which audio codec is compatible, so a clip is never muxed into a file that
/// cannot describe it.</summary>
public enum ExportFormat
{
    Mp4,
    Mkv,
    WebM,
    Mov,
    Avi,
    /// <summary>An animated GIF rather than a container for a codec: it has its
    /// own export path (<see cref="VideoTrimService.ExportGifAsync"/>), no
    /// audio and a file size ceiling. It is not listed in
    /// <see cref="ExportFormats.All"/> - the export dialog offers it as a
    /// separate switch, not as one more container.</summary>
    Gif,
}

/// <summary>Container facts shared by the export dialog and the ffmpeg
/// pipeline: extensions, codec compatibility, audio codec, and whether a
/// stream copy (a remux, no re-encode) is legal for a source codec.</summary>
public static class ExportFormats
{
    public static readonly ExportFormat[] All =
    {
        ExportFormat.Mp4, ExportFormat.Mkv, ExportFormat.WebM,
        ExportFormat.Mov, ExportFormat.Avi,
    };

    /// <summary>The file size a shareable GIF is held to. 10 MB is the limit a
    /// free account can attach in the chat apps and forums people post GIFs in
    /// (the strictest published figure, and inside every paid tier), so a GIF
    /// under it uploads anywhere without being re-encoded. Counted in decimal
    /// megabytes.</summary>
    public const long GifMaxBytes = 10_000_000;

    /// <summary>The GIF is written at this width by default: 480 px is sharp
    /// in a chat column and leaves room for the frame rate under the size
    /// ceiling.</summary>
    public const int DefaultGifWidth = 480;

    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Mp4 => ".mp4",
        ExportFormat.Mkv => ".mkv",
        ExportFormat.WebM => ".webm",
        ExportFormat.Mov => ".mov",
        ExportFormat.Gif => ".gif",
        _ => ".avi",
    };

    public static string DisplayName(ExportFormat format) => format switch
    {
        ExportFormat.Mp4 => "MP4 (.mp4)",
        ExportFormat.Mkv => "MKV (.mkv)",
        ExportFormat.WebM => "WebM (.webm)",
        ExportFormat.Mov => "MOV (.mov)",
        ExportFormat.Gif => "Animated GIF (.gif)",
        _ => "AVI (.avi)",
    };

    public static string ShortName(ExportFormat format) => format switch
    {
        ExportFormat.Mp4 => "MP4",
        ExportFormat.Mkv => "MKV",
        ExportFormat.WebM => "WebM",
        ExportFormat.Mov => "MOV",
        ExportFormat.Gif => "GIF",
        _ => "AVI",
    };

    /// <summary>The container matching a file name, or null when the extension
    /// is not one the dialog offers.</summary>
    public static ExportFormat? FromExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return null;
        var name = extension.Trim();
        if (!name.StartsWith('.'))
            name = "." + name;
        return name.ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => ExportFormat.Mp4,
            ".mkv" or ".mka" => ExportFormat.Mkv,
            ".webm" => ExportFormat.WebM,
            ".mov" => ExportFormat.Mov,
            ".avi" => ExportFormat.Avi,
            ".gif" => ExportFormat.Gif,
            _ => null,
        };
    }

    /// <summary>The container the output path names, falling back to Matroska
    /// (which holds every codec the exporter writes) for an extension ffmpeg
    /// would otherwise have to guess at.</summary>
    public static ExportFormat FromPath(string path)
        => FromExtension(Path.GetExtension(path)) ?? ExportFormat.Mkv;

    /// <summary>
    /// The container the clip window starts on for this source. A file opens on
    /// its own container; a stream opens on MKV, because the extension an HLS or
    /// DASH address carries (<c>.m3u8</c>, <c>.mpd</c>) is a manifest's, not a
    /// container a clip can be written into. One place answers this so the
    /// suggested file name and the dialog's Format box cannot disagree.
    /// </summary>
    public static ExportFormat DefaultForSource(string source)
        => FromPath(source);

    /// <summary>Whether a container can carry a codec. Measured against the
    /// bundled ffmpeg: MOV refuses AV1, WebM accepts only VP8/VP9/AV1, and AVI
    /// is limited to the legacy-friendly H.264 family.</summary>
    public static bool Supports(ExportFormat format, ExportCodec codec) => format switch
    {
        ExportFormat.Mkv => true,
        ExportFormat.Mp4 => true,
        ExportFormat.WebM => codec == ExportCodec.Av1_10,
        ExportFormat.Mov => codec != ExportCodec.Av1_10,
        // A GIF holds a 256-colour palette, not a video codec.
        ExportFormat.Gif => false,
        _ => codec == ExportCodec.H264,
    };

    /// <summary>The codec to write when the requested one cannot be stored in
    /// the container: AV1 for WebM, H.264 for AVI, HEVC elsewhere (smaller than
    /// H.264 at the same quality on every hardware encoder).</summary>
    public static ExportCodec DefaultCodec(ExportFormat format) => format switch
    {
        ExportFormat.WebM => ExportCodec.Av1_10,
        ExportFormat.Avi => ExportCodec.H264,
        // Never used: GIF has no codec choice, it always goes through the GIF
        // encoder. Returned so the resolver stays total.
        ExportFormat.Gif => ExportCodec.H264,
        _ => ExportCodec.Hevc10,
    };

    public static ExportCodec Resolve(ExportFormat format, ExportCodec codec)
        => Supports(format, codec) ? codec : DefaultCodec(format);

    /// <summary>Audio codec for a re-encode. AAC everywhere it is safe, Opus
    /// for WebM (the only audio WebM stores) and MP3 for AVI, where AAC is
    /// poorly supported.</summary>
    public static string[] AudioArgs(ExportFormat format) => format switch
    {
        ExportFormat.WebM => new[] { "-c:a", "libopus", "-b:a", "160k" },
        ExportFormat.Avi => new[] { "-c:a", "libmp3lame", "-b:a", "192k" },
        // A GIF carries no audio stream at all.
        ExportFormat.Gif => Array.Empty<string>(),
        _ => new[] { "-c:a", "aac", "-b:a", "192k" },
    };

    /// <summary>Audio arguments for a stream copy: the source track is copied
    /// whenever the container can hold it, and only WebM/AVI re-encode it to
    /// their own mandatory codec.</summary>
    public static string[] CopyAudioArgs(ExportFormat format) => format switch
    {
        ExportFormat.WebM => new[] { "-c:a", "libopus", "-b:a", "160k" },
        ExportFormat.Avi => new[] { "-c:a", "libmp3lame", "-b:a", "192k" },
        ExportFormat.Gif => Array.Empty<string>(),
        _ => new[] { "-c:a", "copy" },
    };

    /// <summary>Whether the source video stream can be remuxed into the
    /// container untouched. When it cannot, the clip has to be re-encoded even
    /// on the "Original" tier.</summary>
    public static bool CanStreamCopy(ExportFormat format, string? sourceCodec)
    {
        var codec = NormalizeSourceCodec(sourceCodec);
        return format switch
        {
            ExportFormat.Mkv => true,
            ExportFormat.Mp4 => codec is "h264" or "hevc" or "av1" or "mpeg4" or "vp9" or "mpeg2video" or "mjpeg",
            ExportFormat.Mov => codec is "h264" or "hevc" or "mpeg4" or "mpeg2video" or "mjpeg" or "prores",
            ExportFormat.WebM => codec is "vp8" or "vp9" or "av1",
            ExportFormat.Gif => false,
            _ => codec is "h264" or "mpeg4" or "mpeg2video" or "mjpeg" or "vc1" or "wmv3",
        };
    }

    /// <summary>mpv reports its codecs as display strings such as
    /// <c>h264 (High)</c>, <c>hevc (Main 10)</c> or <c>Google VP9</c>; the
    /// compatibility checks only care about the codec name. A known codec name
    /// anywhere in the words wins, because a descriptive prefix is not the codec
    /// (<c>Google VP9</c> used to normalise to <c>google</c>, which produced the
    /// nonsense "MP4 cannot hold GOOGLE" on the Original tier).</summary>
    public static string NormalizeSourceCodec(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
            return string.Empty;

        var name = codec.Trim().ToLowerInvariant();
        var cut = name.IndexOfAny(new[] { '(', ',', '\u00b7', ':' });
        if (cut > 0)
            name = name[..cut];

        var words = name.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var word in words)
        {
            if (CodecAliases.TryGetValue(word, out var mapped))
                return mapped;
        }

        return words.Length > 0 ? words[0] : string.Empty;
    }

    /// <summary>Every spelling of a codec the app can meet, including the short
    /// names mpv puts in front of its descriptions.</summary>
    private static readonly Dictionary<string, string> CodecAliases = new(StringComparer.Ordinal)
    {
        ["avc"] = "h264",
        ["avc1"] = "h264",
        ["h264"] = "h264",
        ["x264"] = "h264",
        ["h265"] = "hevc",
        ["hevc"] = "hevc",
        ["hev1"] = "hevc",
        ["hvc1"] = "hevc",
        ["x265"] = "hevc",
        ["av1"] = "av1",
        ["av01"] = "av1",
        ["vp8"] = "vp8",
        ["vp08"] = "vp8",
        ["vp9"] = "vp9",
        ["vp09"] = "vp9",
        ["vp90"] = "vp9",
        ["mpeg4"] = "mpeg4",
        ["mp4v"] = "mpeg4",
        ["xvid"] = "mpeg4",
        ["divx"] = "mpeg4",
        ["mpeg2video"] = "mpeg2video",
        ["mpeg2"] = "mpeg2video",
        ["m2v"] = "mpeg2video",
        ["prores"] = "prores",
        ["mjpeg"] = "mjpeg",
        ["mjpg"] = "mjpeg",
        ["vc1"] = "vc1",
        ["vc-1"] = "vc1",
        ["wmv3"] = "wmv3",
    };

    public static string CodecName(ExportCodec codec) => codec switch
    {
        ExportCodec.H264 => "H.264",
        ExportCodec.Hevc10 => "HEVC 10-bit",
        _ => "AV1 10-bit",
    };
}
