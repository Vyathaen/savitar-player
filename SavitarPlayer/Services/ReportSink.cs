using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace SavitarPlayer.Services;

/// <summary>What came back from the inbox, whether or not it accepted the report.</summary>
public readonly record struct ReportResult(bool Ok, string Message, string Id)
{
    public static ReportResult Failed(string message) => new(false, message, string.Empty);
}

/// <summary>
/// The one network call a bug report makes, and the payload it carries.
///
/// There is no account and no identity: the report is the description the user
/// typed, the build, the platform, the GPU, the settings, the log tail, the
/// diagnostics file and - if they left it ticked - a screenshot. The log and the
/// diagnostics are safe to send because they were written through
/// <see cref="LogSafe"/>, so nothing is scrubbed here: a second filter at this end
/// would only hide a leak that should never have been written.
/// </summary>
public static class ReportSink
{
    /// <summary>Where reports go. The preview origin while the inbox is being
    /// tried; the production origin replaces it when that is published.</summary>
    public const string DefaultEndpoint = "https://savitar-reports-wsv2ws-preview.freebuff.site/api/report";

    /// <summary>A run can point at another inbox (<c>SAVITAR_REPORT_URL</c>), which
    /// is how the endpoint is exercised against a local or preview Worker without
    /// rebuilding the constant in.</summary>
    public static string Endpoint { get; } =
        Environment.GetEnvironmentVariable("SAVITAR_REPORT_URL") is { Length: > 0 } custom
            ? custom.Trim()
            : DefaultEndpoint;

    public static bool Available => Endpoint.Length > 0;

    /// <summary>The build a report names. The informational version carries a
    /// commit when one was set at build time; the part after <c>+</c> is dropped so
    /// the report names a release and not a revision.</summary>
    public static string Version { get; } = BuildVersion();

    private static string BuildVersion()
    {
        var assembly = typeof(ReportSink).Assembly;
        var version = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is [System.Reflection.AssemblyInformationalVersionAttribute informational]
            ? informational.InformationalVersion
            : assembly.GetName().Version?.ToString() ?? "unknown";

        var plus = version.IndexOf('+');
        return plus > 0 ? version[..plus] : version;
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(40) };

    /// <summary>The log tail the report carries. Two hundred lines is a whole
    /// session's open, probe and playback lines and still a small post.</summary>
    public const int LogLines = 200;

    public static string Platform =>
        $"Windows {Environment.OSVersion.Version} \u00b7 {(Environment.Is64BitProcess ? "x64" : "x86")} \u00b7 {Environment.ProcessorCount} cores";

    public static string Gpu() => GpuText(VulkanProbe.Selected);

    /// <summary>The GPU field: the model, the vendor and the kind, then the driver
    /// build by the vendor's own packed number, in the words
    /// <see cref="DiagnosticsService"/> uses for the same four facts - a report and
    /// the diagnostics file attached to it must not disagree about the machine the
    /// picture came from, and the diagnostics file already names the vendor and the
    /// driver (2026-11-30). A serial number, a LUID and a driver id stay out: this
    /// string is public in the ping, and a model, a vendor, a kind and a driver
    /// build are what a frame time turns on.</summary>
    public static string GpuText(VulkanDeviceInfo? device)
    {
        if (device is null)
            return "none reported";

        var text = $"{device.Name} \u00b7 {device.VendorLabel} \u00b7 {device.TypeLabel}" +
                   $" \u00b7 driverVersion {device.DriverVersionLabel}";
        if (device.DriverName.Length > 0)
            text += " \u00b7 " + device.DriverName;
        if (device.DriverInfo.Length > 0)
            text += " \u00b7 " + device.DriverInfo;
        return text;
    }

    /// <summary>The JSON the Worker accepts. Pure, so the fields can be checked
    /// without a network call.</summary>
    public static string Payload(
        string description,
        string version,
        bool dev,
        string platform,
        string gpu,
        string settingsJson,
        string log,
        string diagnostics,
        byte[]? screenshotJpeg,
        string? contact = null)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("description", description.Trim());
            writer.WriteString("version", version);
            writer.WriteString("stage", dev ? "dev build" : "release");
            writer.WriteString("platform", platform);
            writer.WriteString("gpu", gpu);
            writer.WriteString("settings", LogSafe.Text(settingsJson));
            writer.WriteString("log", log);
            writer.WriteString("diagnostics", diagnostics);

            // Optional and empty in the normal case: it is the only field that could
            // identify the sender, and it exists so an answer has somewhere to go.
            if (!string.IsNullOrWhiteSpace(contact))
                writer.WriteString("contact", contact.Trim());

            if (screenshotJpeg is { Length: > 0 })
                writer.WriteBase64String("screenshot", screenshotJpeg);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// The settings block a report carries, with the three fields that name what the
    /// user owns taken out: the last folder, the recent files and the licence key.
    /// The first two are a viewing history in path form and the third is a secret;
    /// everything else is a preference, which is what a report needs to reproduce a
    /// picture problem. Found by reading a real report back: the log was clean and
    /// the settings still said `D:\Downloads`.
    /// </summary>
    public static string SettingsJson(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings);
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject node)
                return LogSafe.Text(json);

            foreach (var name in PrivateSettings)
                node.Remove(name);

            return node.ToJsonString();
        }
        catch
        {
            return LogSafe.Text(json);
        }
    }

    private static readonly string[] PrivateSettings = { "LastFolder", "RecentFiles", "ExportKey" };

    /// <summary>The log tail, read through a share that tolerates the player's own
    /// open handle. Empty when the file is not there yet.</summary>
    public static string LogTail(int lines = LogLines)
    {
        try
        {
            if (!File.Exists(AppLog.FilePath))
                return string.Empty;

            using var stream = new FileStream(AppLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var kept = new Queue<string>(lines);
            while (reader.ReadLine() is { } line)
            {
                if (kept.Count == lines)
                    kept.Dequeue();
                kept.Enqueue(line);
            }

            return string.Join(Environment.NewLine, kept);
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string DiagnosticsText()
    {
        try
        {
            return File.Exists(DiagnosticsService.Path) ? File.ReadAllText(DiagnosticsService.Path) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>Sends one report. A failure is a message for the card, never an
    /// exception the click handler has to know about.</summary>
    public static async Task<ReportResult> SendAsync(string payload, CancellationToken cancellation = default)
    {
        if (!Available)
            return ReportResult.Failed("No inbox is configured for this build.");

        try
        {
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(Endpoint, content, cancellation);
            var body = await response.Content.ReadAsStringAsync(cancellation);

            if (!response.IsSuccessStatusCode)
            {
                var reason = body;
                try
                {
                    using var parsed = JsonDocument.Parse(body);
                    if (parsed.RootElement.TryGetProperty("error", out var error))
                        reason = error.GetString() ?? body;
                }
                catch
                {
                    // Not JSON: the status line is the message.
                }

                return ReportResult.Failed($"The inbox answered {(int)response.StatusCode}: {reason}");
            }

            var id = string.Empty;
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("id", out var element))
                    id = element.GetString() ?? string.Empty;
            }
            catch
            {
                // An accepted report without an id is still accepted.
            }

            return new ReportResult(true, "Report sent. Thank you.", id);
        }
        catch (Exception ex)
        {
            return ReportResult.Failed("Could not reach the inbox: " + ex.Message);
        }
    }
}
