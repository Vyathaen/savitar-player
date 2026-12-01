using System.IO;
using System.Text.RegularExpressions;

namespace SavitarPlayer.Services;

/// <summary>
/// What is allowed into <c>app.log</c> and <c>diagnostics.txt</c>.
///
/// A playback log is somebody's viewing history and a profile path is somebody's
/// name; both end up pasted into a bug report, so neither is written in the first
/// place. The filter runs at the write (<see cref="AppLog.Write"/> and
/// <see cref="DiagnosticsService"/>), which means the file on disk is already safe
/// to hand over: a report needs no scrubber of its own, and nothing private ever
/// reaches storage where a later change could forget to clean it.
///
/// What survives is what a report needs to be actionable: the drive and extension
/// of a media file, the port of a share address, the folder structure of install
/// paths, and every error message with its identifiers masked.
/// </summary>
public static class LogSafe
{
    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string Machine = Environment.MachineName;

    /// <summary>Media and still extensions: a name with one of these is a file
    /// somebody chose to watch, so the name is dropped and the extension kept.</summary>
    private const string MediaExtensions =
        "mkv|mp4|m4v|avi|mov|webm|ts|m2ts|mpg|mpeg|wmv|flv|ogv|rmvb|vob|3gp|" +
        "jpg|jpeg|png|webp|gif|bmp|avif|jxl|heic|ass|srt|vtt|sup";

    /// <summary>A path, quoted or not, ending in a media or still file:
    /// <c>D:\Downloads\A Film.mkv</c> becomes <c>D:\…\&lt;file&gt;.mkv</c>, and a
    /// UNC share keeps its shape with the server name gone.</summary>
    /// <remarks>
    /// The drive may be followed by either separator: the player writes its own
    /// paths with backslashes, but a path it was handed is normalised with forward
    /// slashes, and the first version of this rule missed exactly those.
    /// </remarks>
    private static readonly Regex MediaPath = new(
        @"(?<root>[A-Za-z]:[\\/]|[\\/]{2})(?:[^\\/\r\n""'|<>:*?]*[\\/])*(?<name>[^\\/\r\n""'|<>:*?]+)\.(?<ext>" +
        MediaExtensions + @")\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>A bare file name with a media extension - a log line that already
    /// dropped its folder, or a name quoted on its own. Spaces are allowed inside
    /// it because a title is usually more than one word.</summary>
    private static readonly Regex MediaName = new(
        @"(?<![\w\\/:*?""'<>|.-])(?<name>[^\r\n\\/:*?""'<>|]{1,180}?)\.(?<ext>" + MediaExtensions + @")\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>An http(s) address: scheme and port-ish shape kept, host gone.</summary>
    private static readonly Regex Url = new(
        @"(?<scheme>https?://)(?<host>[^\s/""':]+)(?<port>:\d+)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Ipv4 = new(
        @"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled);

    /// <summary>IPv6 only in its compressed form, which is what a share or socket
    /// error prints - an uncompressed one is indistinguishable from a timestamp.</summary>
    private static readonly Regex Ipv6 = new(
        @"\b[0-9a-f]{0,4}(?::[0-9a-f]{0,4})*::[0-9a-f:]*[0-9a-f]\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Email = new(
        @"[\w.+-]+@[\w-]+(?:\.[\w-]+)+", RegexOptions.Compiled);

    /// <summary>Long mixed-alphabet runs are keys and tokens. Hex is left alone:
    /// a sha256 is how a pack download is proved, and it identifies nothing. A crash
    /// report's own file name is left alone too: <c>crash-20261130-021518-0xFFFFFFFF</c>
    /// is 34 mixed characters, so the first version masked it and turned the one log
    /// line that says where the report went into `dumps\&lt;token&gt;.txt`.</summary>
    private static readonly Regex Token = new(
        @"\b(?=[A-Za-z0-9_-]{32,}\b)(?![0-9a-fA-F]+\b)(?!crash-\d{8}-\d{6})(?![A-Za-z0-9_-]*0x[0-9A-Fa-f]{8}\b)[A-Za-z0-9_-]+\b",
        RegexOptions.Compiled);

    /// <summary>The profile path, with the separator after it kept: masking the
    /// backslash too turned <c>…\Documents\x</c> into <c>%USERPROFILE%Documents</c>.</summary>
    private static readonly Regex ProfilePath = new(
        Regex.Escape(Profile.TrimEnd('\\')) + @"(?<sep>[\\/]?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MachineName = new(
        @"\b" + Regex.Escape(Machine) + @"\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>One log line, or a whole diagnostics file, made safe. Safe to call
    /// twice: every replacement is a token no rule matches again.</summary>
    public static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value ?? string.Empty;

        var text = value;

        if (Profile.Length > 3)
            text = ProfilePath.Replace(text, "%USERPROFILE%${sep}");

        if (Machine.Length >= 3)
            text = MachineName.Replace(text, "%COMPUTERNAME%");

        text = Url.Replace(text, "${scheme}<address>${port}");
        text = MediaPath.Replace(text, m =>
            m.Groups["root"].Value + "…\\<file>." + m.Groups["ext"].Value);
        text = MediaName.Replace(text, "<file>.${ext}");
        text = Email.Replace(text, "<email>");
        text = Ipv4.Replace(text, "<address>");
        text = Ipv6.Replace(text, "<address>");
        text = Token.Replace(text, "<token>");

        return text;
    }

    /// <summary>A media path for a log line, with the folder and name gone. Kept as
    /// a named entry point because the player formats the same path in several
    /// places, and saying what is happening reads better than a bare
    /// <see cref="Text"/> call at each of them.</summary>
    public static string Media(string? path) => Text(path);

    /// <summary>The extension of a media file, without the file: the one fact about
    /// it a report can use without learning what somebody watches.</summary>
    public static string Extension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension.Length is > 1 and < 8 ? extension : string.Empty;
    }
}
