using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using SavitarPlayer.Services;

namespace SavitarPlayer;

/// <summary>
/// The addresses behind the three community buttons in the title bar: the community
/// server and its support channel, the tip page, and the block of text the report
/// button puts on the clipboard.
///
/// All are constants rather than settings, and the title bar hides a button while
/// its address is empty, so a build with no address offers no button instead of one
/// that goes nowhere.
///</summary>
/// <remarks>
/// The tip page is the only money in the app, and it is opened, not drawn: the
/// heart is a link, so a press hands the browser the page and there is no card to
/// read first (2026-11-30). A tip is not a purchase, nothing is unlocked by it, and
/// the player holds no session or cut for it either way.
/// </remarks>
/// The invite is permanent and unlimited, because it is the address the download
/// page prints: an expiring invite would turn that page into a dead link.
/// </summary>
public static class CommunityLinks
{
    /// <summary>The community server, as an invite that never expires.</summary>
    public const string ServerUrl = "https://discord.gg/g5HzuXYPAs";

    /// <summary>The server the invite joins, and the channel a report belongs in.
    /// A channel link is not an invite: it opens the server for someone already in
    /// it and offers to join for someone who is not.</summary>
    public const string GuildId = "1576740717378928730";
    public const string SupportChannelId = "1576745100007051485";

    public static string SupportUrl => $"https://discord.com/channels/{GuildId}/{SupportChannelId}";

    /// <summary>The published tip page. Until this is filled the heart is hidden;
    /// nothing here invents an address.</summary>
    public const string TipUrl = "https://ko-fi.com/savitarmedia";

    public static bool ServerAvailable => ServerUrl.Trim().Length > 0;

    public static bool TipAvailable => TipUrl.Trim().Length > 0;

    public static bool SupportAvailable =>
        GuildId.Trim().Length > 0 && SupportChannelId.Trim().Length > 0;

    /// <summary>Opens an address in whatever Windows opens addresses with. False
    /// when there is nothing registered to take it, which is a machine that has no
    /// browser - the log line is the only trace, and the report is on the clipboard
    /// either way.</summary>
    public static bool Open(string address)
    {
        try
        {
            Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"link: cannot open {address}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The block the report button copies: which build this is, where its own
    /// diagnostics are, and the tail of the log. The lines are the ones a report
    /// needs and the ones a user cannot be asked to find - `diagnostics.txt` and
    /// `dumps\` are written beside the log, so one block points at all three
    /// without attaching anything.
    /// </summary>
    public static string Report(bool dev, int logLines = 40)
    {
        var version = typeof(CommunityLinks).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(CommunityLinks).Assembly.GetName().Version?.ToString()
            ?? "unknown";

        // The informational version carries the commit when one is set; a build
        // from this tree does not, so the plus sign only ever appears elsewhere.
        var plus = version.IndexOf('+');
        if (plus > 0)
            version = version[..plus];

        var text = new StringBuilder();
        text.AppendLine($"Savitar Player {version} ({(dev ? "dev build" : "release")})");
        text.AppendLine($"Windows {Environment.OSVersion.Version} · {(Environment.Is64BitProcess ? "x64" : "x86")} · {Environment.ProcessorCount} cores");
        text.AppendLine($"log: {AppLog.FilePath}");
        text.AppendLine($"diagnostics: {DiagnosticsService.Path}");
        text.AppendLine($"dumps: {Path.Combine(AppPaths.Folder, "dumps")}");

        var tail = Tail(AppLog.FilePath, logLines);
        if (tail.Length > 0)
        {
            text.AppendLine();
            text.AppendLine($"--- last {logLines} log lines ---");
            text.Append(tail);
        }

        return text.ToString();
    }

    private static string Tail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path))
                return string.Empty;

            // A log the player is writing has an open handle; FileShare.ReadWrite
            // is what lets this read it while playback appends to it.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var kept = new Queue<string>(lines);
            while (reader.ReadLine() is { } line)
            {
                if (kept.Count == lines)
                    kept.Dequeue();
                kept.Enqueue(line);
            }

            return kept.Count == 0 ? string.Empty : string.Join(Environment.NewLine, kept) + Environment.NewLine;
        }
        catch
        {
            return string.Empty;
        }
    }
}
