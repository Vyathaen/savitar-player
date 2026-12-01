using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SavitarPlayer.Services;
using SavitarPlayer.Services.Share;

namespace SavitarPlayer.Tests;

/// <summary>
/// The rules the player is built on, as executable checks. Deliberately a plain
/// console runner with no test-framework package: the repository has no NuGet
/// test dependency, and `dotnet run --project tests/SavitarPlayer.Tests -c
/// Release` is the whole invocation. One line per check, exit code 1 on any
/// failure, so the release step can gate on it.
/// </summary>
internal static class Program
{
    private static int _checks;
    private static int _failures;

    private static int Main()
    {
        Console.WriteLine("Savitar Player checks");

        DisplayCapabilityRules();
        CalibrationFitRules();
        FramePlanRules();
        ExportRules();
        HdrTransferRules();
        CalibrationRules();
        SharpnessRules();
        SharpenLevelRules();
        DebandRules();
        FolderRules();
        ShareSharingRules();
        ComputePackRules();
        FrameEngineRules();
        ComputePackDownloadRules();
        DialogueBoostRules();
        EqSpeakerLayoutRules();
        NetworkUrlRules();
        AsrRules();
        HelperProcessRules();
        TranslatorShutdownRules();
        CursorRules();
        DropDiagnosisRules();
        TourRules();
        ThemeRules();
        LicenceRules();
        CommunityRules();
        LogSafeRules();
        ReportRules();

        Console.WriteLine();
        Console.WriteLine(_failures == 0
            ? $"all {_checks} checks passed"
            : $"{_failures} of {_checks} checks failed");
        return _failures == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------
    // Themes
    // ------------------------------------------------------------------

    /// <summary>
    /// The shipped themes, and the rules that keep a theme from breaking the
    /// interface: colours only, every token resolved, partial files inherited.
    /// </summary>
    private static void ThemeRules()
    {
        Group("Themes");

        var assembly = typeof(ThemePalette).Assembly;
        var embedded = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("SavitarPlayer.Themes.", StringComparison.Ordinal) &&
                           name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Check("built-in themes ship inside the app", embedded.Count >= 3, string.Join(", ", embedded));

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parsed = new List<ThemeDefinition>();
        foreach (var name in embedded)
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var ok = ThemePalette.TryParse(reader.ReadToEnd(), name, builtIn: true, out var theme, out var error);
            Check($"{name} parses", ok && theme is not null, error);
            if (theme is null)
                continue;

            Check($"{theme.Id} has no unknown tokens", theme.Warnings.Count == 0, string.Join("; ", theme.Warnings));
            Check($"{theme.Id} id is unique", !seen.ContainsKey(theme.Id), theme.Id);
            seen[theme.Id] = name;
            parsed.Add(theme);
        }

        foreach (var theme in parsed)
        {
            var missing = ThemePalette.Tokens.Concat(ThemePalette.DerivedTokens)
                .Where(token => !theme.Colors.ContainsKey(token))
                .ToList();
            Check($"{theme.Name} resolves every token", missing.Count == 0, string.Join(", ", missing));

            var broken = ThemePalette.Tokens
                .Where(token => !ThemePalette.TryArgb(theme.Hex(token), out _))
                .ToList();
            Check($"{theme.Name} colours are hex", broken.Count == 0, string.Join(", ", broken));
        }

        var shipped = parsed.FirstOrDefault(theme => theme.Id == ThemePalette.DefaultThemeId);
        Check("savitar.json matches the palette defaults", shipped is not null &&
            ThemePalette.Tokens.All(token =>
                ThemePalette.TryArgb(shipped.Hex(token), out var a) &&
                ThemePalette.TryArgb(ThemePalette.Default[token], out var b) && a == b),
            shipped?.Id ?? "missing");

        // A theme that names one colour keeps the rest: the modular part.
        var partial = ThemePalette.TryParse(
            """{ "id": "tiny", "name": "Tiny", "colors": { "accent": "#123456" } }""",
            null, builtIn: false, out var tiny, out var partialError);
        Check("a partial theme parses", partial && tiny is not null, partialError);
        Check("a partial theme inherits the base surfaces",
            tiny is not null && tiny.Hex("background") == ThemePalette.Default["background"],
            tiny?.Hex("background") ?? "null");
        Check("a partial theme's accent reaches the gradient",
            tiny is not null && tiny.Hex("gradientEnd") == "#123456", tiny?.Hex("gradientEnd") ?? "null");
        Check("the tab fill is derived from the accent, not copied from it",
            tiny is not null && tiny.Hex("tabFill") != tiny.Hex("accent"), tiny?.Hex("tabFill") ?? "null");

        // Dimensions are deliberately not part of the format.
        var withWidth = ThemePalette.TryParse(
            """{ "id": "bad", "name": "Bad", "colors": {}, "width": 40 }""",
            null, builtIn: false, out _, out var widthError);
        Check("a theme cannot carry a dimension", !withWidth && widthError.Contains("width"), widthError);

        var badColour = ThemePalette.TryParse(
            """{ "id": "bad", "name": "Bad", "colors": { "accent": "violet" } }""",
            null, builtIn: false, out _, out var colourError);
        Check("a theme rejects a non-hex colour", !badColour && colourError.Contains("accent"), colourError);

        var typo = ThemePalette.TryParse(
            """{ "id": "typo", "name": "Typo", "colors": { "acccent": "#123456" } }""",
            null, builtIn: false, out var typoTheme, out _);
        Check("an unknown token warns instead of applying",
            typo && typoTheme is not null && typoTheme.Warnings.Count == 1 &&
            typoTheme.Hex("accent") == ThemePalette.Default["accent"],
            typoTheme is null ? "null" : string.Join("; ", typoTheme.Warnings));

        Check("the shipped default is called Basic",
            shipped?.Name == "Basic", shipped?.Name ?? "missing");

        // A look is data too: a theme may name a shipped skin and a backdrop,
        // never a measurement - the numbers live in LookCatalog.
        var withLook = ThemePalette.TryParse(
            """{ "id": "hud", "name": "Hud", "colors": {}, "look": { "buttons": "grand", "backdrop": "poster.jpg", "backdropDim": 0.5 } }""",
            null, builtIn: false, out var hud, out var lookError);
        Check("a theme can name a shipped look and a backdrop",
            withLook && hud is not null && hud.Look.Buttons == "grand" &&
            hud.Look.Backdrop == "poster.jpg" && Math.Abs(hud.Look.BackdropDim - 0.5) < 0.001,
            lookError);

        var lookRadius = ThemePalette.TryParse(
            """{ "id": "hud", "name": "Hud", "colors": {}, "look": { "radius": 4 } }""",
            null, builtIn: false, out _, out var lookRadiusError);
        Check("a look cannot carry a measurement",
            !lookRadius && lookRadiusError.Contains("radius"), lookRadiusError);

        var backdropPath = ThemePalette.TryParse(
            """{ "id": "hud", "name": "Hud", "colors": {}, "look": { "backdrop": "..\\evil.jpg" } }""",
            null, builtIn: false, out _, out var backdropError);
        Check("a backdrop must be a bare file name",
            !backdropPath && backdropError.Contains("backdrop"), backdropError);

        // Grand carried a poster backdrop until 0.60.82. It is colours and shape
        // only now, because the trade dress in that art was someone else's.
        var grandTheme = parsed.FirstOrDefault(theme => theme.Id == "grand");
        Check("the Grand theme ships its look and no borrowed art",
            grandTheme is not null && grandTheme.Look.Buttons == "grand" && !grandTheme.Look.HasBackdrop,
            grandTheme is null ? "missing" : $"{grandTheme.Look.Buttons}/{grandTheme.Look.Backdrop}");

        Check("every shipped look resolves, and an unknown name falls back",
            LookCatalog.All.Count >= 2 &&
            LookCatalog.Resolve("grand").Name == "grand" &&
            LookCatalog.Resolve("not-a-look").Name == LookCatalog.DefaultName,
            string.Join(", ", LookCatalog.All.Select(skin => skin.Name)));

        Check("the Grand look squares the controls and doubles the outline",
            LookCatalog.Grand.ControlRadius < LookCatalog.Default.ControlRadius &&
            LookCatalog.Grand.Outline > LookCatalog.Default.Outline,
            $"{LookCatalog.Grand.ControlRadius}/{LookCatalog.Grand.Outline}");

        Check("no shipped theme paints a backdrop",
            parsed.All(theme => !theme.Look.HasBackdrop),
            string.Join(", ", parsed.Where(theme => theme.Look.HasBackdrop).Select(theme => theme.Id)));

        // System is not a file: it is built from the Windows accent and the
        // light/dark setting, so both palettes are checked here. A generated
        // palette has no author to catch a missing token.
        const uint windowsAccent = 0xFF0078D4;
        var systemDark = ThemePalette.Resolve(SystemTheme.Build(windowsAccent, light: false));
        var systemLight = ThemePalette.Resolve(SystemTheme.Build(windowsAccent, light: true));

        Check("System (dark) keeps the Windows accent",
            systemDark["accent"] == "#0078D4", systemDark["accent"]);
        Check("System (light) keeps the Windows accent",
            systemLight["accent"] == "#0078D4", systemLight["accent"]);
        Check("System (dark) resolves every token",
            ThemePalette.Tokens.Concat(ThemePalette.DerivedTokens)
                .All(token => systemDark.ContainsKey(token)), "tokens");
        Check("System (light) resolves every token",
            ThemePalette.Tokens.Concat(ThemePalette.DerivedTokens)
                .All(token => systemLight.ContainsKey(token)), "tokens");
        Check("System (dark) is light text on a dark window",
            Luminance(systemDark["text"]) > Luminance(systemDark["background"]) + 0.5,
            $"{systemDark["text"]} on {systemDark["background"]}");
        Check("System (light) is dark text on a light window",
            Luminance(systemLight["text"]) < Luminance(systemLight["background"]) - 0.5,
            $"{systemLight["text"]} on {systemLight["background"]}");
        Check("System derives a second accent that leaves the background",
            systemDark["gold"] != systemDark["accent"] &&
            Luminance(systemDark["gold"]) > Luminance(systemDark["background"]),
            $"{systemDark["gold"]} on {systemDark["background"]}");
        Check("a greyscale Windows accent falls back to the default blue",
            SystemTheme.Build(0xFF808080, light: false)["accent"] != "#808080",
            SystemTheme.Build(0xFF808080, light: false)["accent"]);

        Check("blending keeps the first colour at 0", ThemePalette.Mix(0xFF000000, 0xFFFFFFFF, 0) == 0xFF000000, "mix 0");
        Check("blending reaches the second at 1", ThemePalette.Mix(0xFF000000, 0xFFFFFFFF, 1) == 0xFFFFFFFF, "mix 1");
    }

    // ------------------------------------------------------------------
    // Network sharing
    // ------------------------------------------------------------------

    private static void ShareSharingRules()
    {
        Group("Network sharing");

        var sampled = DateTime.UtcNow;
        var playing = new ShareTimeline(100, false, 1, sampled);
        Near("a playing share advances with the clock",
            playing.PositionAt(sampled.AddSeconds(2)), 102, 1e-6);
        Near("a paused share does not advance",
            new ShareTimeline(100, true, 1, sampled).PositionAt(sampled.AddSeconds(5)), 100, 1e-9);
        Near("the viewer target is the host clock minus the delay",
            ShareRules.SyncTarget(playing, sampled.AddSeconds(2), 0.5), 101.5, 1e-6);
        Check("drift under half a second is left alone",
            !ShareRules.NeedsResync(101.2, 101.5, false), "101.2 vs 101.5");
        Check("drift past half a second resyncs",
            ShareRules.NeedsResync(100.0, 101.5, false), "100.0 vs 101.5");
        Near("the delay is the round trip plus the chosen buffer",
            ShareRules.CompensatedDelay(0.05, 0.60), 0.65, 1e-9);
        Near("the shipped buffer keeps a LAN join on its own cushion",
            ShareRules.CompensatedDelay(0.001), ShareRules.DefaultBufferSeconds, 1e-9);
        Near("the lowest choice keeps a LAN join on the floor",
            ShareRules.CompensatedDelay(0.001, ShareRules.MinDelaySeconds), ShareRules.MinDelaySeconds, 1e-9);
        Check("the buffer box offers two choices",
            ShareRules.BufferChoices.Count == 2,
            string.Join(", ", ShareRules.BufferChoices.Select(choice => choice.Label)));
        Check("the buffer box reads its label, not its record",
            ShareRules.BufferChoices[0].ToString() == ShareRules.BufferChoices[0].Label,
            ShareRules.BufferChoices[0].ToString());
        Near("a stored 0.10 buffer lands on the low-latency choice",
            ShareRules.SnapToBufferChoice(0.10), ShareRules.MinDelaySeconds, 1e-9);
        Near("a stored 0.25 buffer lands on the low-latency choice",
            ShareRules.SnapToBufferChoice(0.25), ShareRules.MinDelaySeconds, 1e-9);
        Near("a file written before the buffer existed opens on smooth",
            ShareRules.SnapToBufferChoice(0), 0.60, 1e-9);
        Near("a stored 0.60 buffer stays smooth",
            ShareRules.SnapToBufferChoice(0.60), 0.60, 1e-9);
        Check("smooth is the shipped default",
            Math.Abs(ShareRules.DefaultBufferSeconds - 0.60) < 1e-9 &&
            Math.Abs(ShareRules.BufferChoices[^1].Seconds - ShareRules.DefaultBufferSeconds) < 1e-9,
            string.Join(", ", ShareRules.BufferChoices.Select(choice => choice.Label)));
        Check("the first entry is still the lowest cushion",
            ShareRules.BufferChoices[0].Seconds == ShareRules.MinDelaySeconds &&
            ShareRules.BufferChoices[0].Seconds < ShareRules.BufferChoices[^1].Seconds,
            string.Join(", ", ShareRules.BufferChoices.Select(choice => choice.Seconds)));
        Near("a file written before the buffer existed ships the default",
            ShareRules.SnapToBufferChoice(0), ShareRules.DefaultBufferSeconds, 1e-9);
        Near("the delay clamps at two seconds",
            ShareRules.CompensatedDelay(9), 2.0, 1e-9);
        Check("the shipped default is one of the choices",
            ShareRules.BufferChoices.Any(choice => Math.Abs(choice.Seconds - ShareRules.DefaultBufferSeconds) < 1e-9),
            string.Join(", ", ShareRules.BufferChoices.Select(choice => choice.Seconds)));
        Near("the host takes an inaudible compensation on its own sound",
            ShareRules.HostAudioCompensation(0.03), 0.03, 1e-9);
        Near("the host leaves its own sound alone at the wide buffer",
            ShareRules.HostAudioCompensation(0.62), 0.0, 1e-9);
        Near("the compensation stops at the lip-sync threshold",
            ShareRules.HostAudioCompensation(ShareRules.HostAudioCompensationMaxSeconds),
            ShareRules.HostAudioCompensationMaxSeconds, 1e-9);
        Near("a delay past the threshold compensates nothing",
            ShareRules.HostAudioCompensation(ShareRules.HostAudioCompensationMaxSeconds + 0.01), 0.0, 1e-9);
        Near("no viewer means no host compensation",
            ShareRules.HostAudioCompensation(0), 0.0, 1e-9);
        Check("a viewer ahead of the clock slows down",
            ShareRules.CatchUpSpeed(0.2) < 0.99,
            ShareRules.CatchUpSpeed(0.2).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        Check("a viewer behind the clock speeds up",
            ShareRules.CatchUpSpeed(-0.2) > 1.01,
            ShareRules.CatchUpSpeed(-0.2).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        Check("drift inside the dead band leaves the speed alone",
            ShareRules.CatchUpSpeed(0.01) == 1.0, ShareRules.CatchUpSpeed(0.01).ToString("0.###"));
        Check("drift past the resync threshold is left to the seek",
            ShareRules.CatchUpSpeed(0.7) == 1.0, ShareRules.CatchUpSpeed(0.7).ToString("0.###"));
        Check("catch-up stays inside ten percent",
            Math.Abs(ShareRules.CatchUpSpeed(0.49) - 1.0) <= 0.101,
            ShareRules.CatchUpSpeed(0.49).ToString("0.###"));
        Check("catch-up leaves a 4× viewer alone inside the dead band",
            ShareRules.CatchUpSpeed(0.01, 4.0) == 4.0,
            ShareRules.CatchUpSpeed(0.01, 4.0).ToString("0.###"));
        Check("catch-up slows a 3× viewer without clamping it to 2×",
            ShareRules.CatchUpSpeed(0.2, 3.0) is > 2.0 and < 3.0,
            ShareRules.CatchUpSpeed(0.2, 3.0).ToString("0.###"));
        Near("a resync seek is aimed past the clock by the seek time",
            ShareRules.SeekDestination(100, 1.2, 0), 101.2, 1e-9);
        Near("a resync seek never passes the end of the film",
            ShareRules.SeekDestination(99, 5, 100), 100, 1e-9);
        Near("a first resync with no measured seek time aims at the clock",
            ShareRules.SeekDestination(100, 0, 0), 100, 1e-9);
        Near("the seek lead follows a slower seek",
            ShareRules.NextSeekLead(0, 1.0), 0.6, 1e-9);
        Near("an implausible seek time leaves the lead alone",
            ShareRules.NextSeekLead(0.5, 9), 0.5, 1e-9);
        Near("the seek lead never exceeds three seconds",
            ShareRules.NextSeekLead(3.0, 3.4), 3.0, 1e-9);

        Check("range: bytes=100-199",
            HttpRange.TryParse("bytes=100-199", 1000, out var start, out var end) &&
            start == 100 && end == 199, $"{start}-{end}");
        Check("range: bytes=900-",
            HttpRange.TryParse("bytes=900-", 1000, out start, out end) &&
            start == 900 && end == 999, $"{start}-{end}");
        Check("range: bytes=-50",
            HttpRange.TryParse("bytes=-50", 1000, out start, out end) &&
            start == 950 && end == 999, $"{start}-{end}");
        Check("a range past the end is refused",
            !HttpRange.TryParse("bytes=2000-", 1000, out _, out _), "bytes=2000-");

        ShareServerRoundTrip().GetAwaiter().GetResult();
    }

    private static async Task ShareServerRoundTrip()
    {
        var file = Path.Combine(Path.GetTempPath(), "savitar-share-check.bin");
        var content = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();
        await File.WriteAllBytesAsync(file, content);

        var server = ShareServer.Start(file, "Check PC", new ShareMeta("check.bin", 30, 1920, 1080, 24, false, 42.5));
        try
        {
            server.Anchor(10, false, 1);
            using var http = new HttpClient { BaseAddress = new Uri(server.LoopbackAddress) };

            var json = await http.GetStringAsync("share");
            var state = JsonSerializer.Deserialize<ShareState>(
                json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Check("the share state names the file",
                state is { FileName: "check.bin", Name: "Check PC" }, json);
            Check("the share state carries the host clock", state is { Position: >= 10 },
                state?.Position.ToString("0.###") ?? "null");
            Check("the share state carries the file's bitrate", state is { BitrateMbps: 42.5 },
                state?.BitrateMbps.ToString("0.#") ?? "null");

            server.Anchor(12.5, true, 1);
            var pausedState = JsonSerializer.Deserialize<ShareState>(
                await http.GetStringAsync("share"), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Check("a paused anchor is published as paused",
                pausedState is { Paused: true } && Math.Abs((pausedState?.Position ?? 0) - 12.5) < 0.01,
                pausedState is null ? "null" : $"{pausedState.Paused} at {pausedState.Position:0.###}s");

            var command = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ControlRequested += action => command.TrySetResult(action);
            await http.GetStringAsync("control?action=pause");
            var received = await Task.WhenAny(command.Task, Task.Delay(2000)) == command.Task
                ? command.Task.Result
                : "(none)";
            Check("a viewer's pause reaches the host", received == "pause", received);

            using var request = new HttpRequestMessage(HttpMethod.Get, "media/check.bin");
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(10, 19);
            using var response = await http.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Check("a byte range answers 206",
                response.StatusCode == System.Net.HttpStatusCode.PartialContent,
                response.StatusCode.ToString());
            Check("the range returns exactly those bytes",
                bytes.Length == 10 && bytes[0] == 10 && bytes[9] == 19,
                string.Join(",", bytes));

            var delayText = await http.GetStringAsync("register?id=check&delay=0.42");
            Check("registration returns the host delay", delayText == "0.42", delayText);
        }
        finally
        {
            await server.DisposeAsync();
            try { File.Delete(file); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // HDR capability resolution
    // ------------------------------------------------------------------

    private static void DisplayCapabilityRules()
    {
        Group("HDR capability");

        var auto = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Auto, 0, 0, Sdr());
        Check("Auto reads the EDID peak on an SDR desktop",
            auto.PeakNits == 465 && auto.PeakSource == HdrCapabilitySource.Edid,
            Describe(auto));
        Near("Auto keeps the EDID black", auto.BlackNits, 0.001, 1e-9);
        Near("the EDID pair is the contrast", auto.Contrast, 465_000, 0.5);

        var manual = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 465, 0.2, Sdr());
        Near("Manual 465 nit at 0.2 nit resolves to 2325:1",
            manual.Contrast, 2325, 0.5);
        Check("Manual keeps both numbers as typed",
            manual.PeakSource == HdrCapabilitySource.User &&
            manual.BlackSource == HdrCapabilitySource.User,
            Describe(manual));

        var floorAtPeak = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 1000, 2000, Sdr());
        Check("a floor at or above the peak is not a floor",
            floorAtPeak.BlackNits < floorAtPeak.PeakNits,
            Describe(floorAtPeak));

        var hdrAuto = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Auto, 0, 0, Hdr());
        Near("HDR Auto keeps the panel's peak", hdrAuto.PeakNits, 465, 0.5);
        Near("HDR Auto takes the nominal 800,000:1 floor",
            hdrAuto.BlackNits, 465.0 / 800_000, 1e-9);
        Check("HDR Auto labels the floor nominal",
            hdrAuto.BlackSource == HdrCapabilitySource.Nominal,
            Describe(hdrAuto));

        var tier = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.DisplayHdr1000, 0, 0, Hdr());
        Near("a tier picked on an HDR output keeps its peak", tier.PeakNits, 1000, 0.5);
        Check("a tier picked on an HDR output is the user's value",
            tier.PeakSource == HdrCapabilitySource.User, Describe(tier));

        var hdrManual = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 1000, 2, Hdr());
        Near("a typed pair reaches the HDR path", hdrManual.PeakNits, 1000, 0.5);
        Near("a typed floor reaches the HDR path", hdrManual.BlackNits, 2, 1e-6);
        Near("the typed pair is 500:1", hdrManual.Contrast, 500, 0.5);

        var oled = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Oled, 0, 0, Sdr());
        Check("OLED has infinite contrast",
            double.IsPositiveInfinity(oled.Contrast), Describe(oled));

        // 0.60.75: OLED is a floor of zero inside Manual, so the capability had to
        // stay reachable when the OLED row left the list.
        var manualInfinite = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 1000, 0, Sdr());
        Check("Manual with a floor of zero is infinite contrast",
            double.IsPositiveInfinity(manualInfinite.Contrast) &&
            manualInfinite.BlackNits == 0 && manualInfinite.PeakNits == 1000,
            Describe(manualInfinite));

        var manualInfiniteHdr = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 1000, 0, Hdr());
        Check("an infinite floor survives the HDR path unchanged",
            double.IsPositiveInfinity(manualInfiniteHdr.Contrast) &&
            manualInfiniteHdr.PeakNits == 1000,
            Describe(manualInfiniteHdr));

        Near("a patch above an infinite floor still maps to a code",
            CalibrationMapping.Code10(1000, 0, 1000), CalibrationMapping.Code10Max, 0.5);

        // 2026-12-01: the headroom hint is about the choice, never about the panel.
        // A television whose own peak sits just above its reference white is not
        // doing anything wrong, so the card stays quiet about it.
        Check("a panel's own peak just over its white is not called compressed",
            !CalibrationFit.WarnsCompression(465, 360, 465));
        Check("a peak pulled under the panel's is called compressed",
            CalibrationFit.WarnsCompression(250, 200, 1000));
        Check("a peak with real headroom over the white is not",
            !CalibrationFit.WarnsCompression(465, 200, 465));
        Check("the dimmest pair on an SDR desktop is called compressed",
            CalibrationFit.WarnsCompression(100, 80, 465));
        Check("an unknown panel never earns the line",
            !CalibrationFit.WarnsCompression(100, 80, 100) &&
            !CalibrationFit.WarnsCompression(0, 80, 465));

        // 2026-12-01: All speakers overrides the per-speaker curves instead of
        // stacking on them. Bench arithmetic (bench/surround71.py, 7.1, 1 kHz on
        // every channel): a +6 dB whole-mix curve lifts all eight channels by 6,
        // and the same curve plus a +6 dB curve on the LFE put that channel at
        // +12 - two filters deep, which is what the card could not show.
        var allWins = new AppSettings();
        allWins.AudioEqBands[9] = -12;
        allWins.AudioEqChannelBands[1] = AudioDsp.PresetGains("Bass Boost");
        Check("all speakers overrides the speaker curves",
            AudioDsp.AllOverridesSpeakers(allWins));
        Check("the speaker curves leave the chain while all speakers has bands",
            AudioDsp.BuildGraph(allWins, 8).Contains("equalizer=f=16000", StringComparison.Ordinal) &&
            !AudioDsp.BuildGraph(allWins, 8).Contains("anequalizer", StringComparison.Ordinal));

        var speakersOnly = new AppSettings();
        speakersOnly.AudioEqChannelBands[1] = AudioDsp.PresetGains("Bass Boost");
        Check("a flat all speakers curve leaves the speaker curves playing",
            AudioDsp.BuildGraph(speakersOnly, 8).Contains("anequalizer='c1", StringComparison.Ordinal));
        Check("the override is only announced when a speaker curve would go quiet",
            !AudioDsp.AllOverridesSpeakers(speakersOnly));

        // 2026-12-01: the CCD enabled bit is sticky. This PC reads 0x7 (supported,
        // enabled, wide colour) with the desktop in SDR, so the active mode decides
        // and the bit is only the fallback for an older API.
        Check("WCG is not HDR, whatever the enabled bit says",
            !DisplayHdrService.IsHdrActive(true, 1, 0x7));
        Check("the active HDR mode is HDR",
            DisplayHdrService.IsHdrActive(true, 2, 0x3));
        Check("SDR is SDR", !DisplayHdrService.IsHdrActive(true, 0, 0x7));
        Check("without a mode field the enabled bit is used",
            DisplayHdrService.IsHdrActive(false, 0, 0x3) &&
            !DisplayHdrService.IsHdrActive(false, 0, 0x1));

        // 2026-12-01: the peak can never sit below the reference white it is
        // anchored to. Windows reports a 360-nit white on this HDR desktop and the
        // card's floor is 100 nit, so the pair used to go out inverted; it is held
        // at the white instead.
        var underWhite = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 100, 0, Hdr());
        Check("a peak below the reference white is held at it",
            Math.Abs(underWhite.PeakNits - 360) < 0.5 &&
            Math.Abs(underWhite.SdrWhiteNits - 360) < 0.5,
            Describe(underWhite));
        Check("holding the peak at the white keeps the contrast infinite",
            double.IsPositiveInfinity(underWhite.Contrast), Describe(underWhite));

        var underWhiteSdr = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 100, 0, Sdr());
        Check("on an SDR desktop the 100-nit floor is above the 80-nit white",
            underWhiteSdr.PeakNits == 100, Describe(underWhiteSdr));

        // The `Compressed 100` chip's pair, and what it resolves to on a desktop
        // whose white it clears.
        Check("the compressed chip's pair is 100 nit over a black of zero",
            DisplayHdrService.CompressedPair == (100d, 0d),
            $"{DisplayHdrService.CompressedPair}");
        var compressed = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 100, 0, Sdr());
        Check("the compressed pair resolves to 100 nit over infinite black",
            compressed.PeakNits == 100 && compressed.BlackNits == 0 &&
            double.IsPositiveInfinity(compressed.Contrast), Describe(compressed));

        // The card's provenance line in both states this PC has shown: SDR mode
        // prints the panel's own pair, HDR mode the nominal floor.
        var sdrFloor = DisplayHdrService.FloorSource(
            DisplayHdrService.ResolveCapability(HdrDisplayProfile.Auto, 0, 0, Sdr()));
        Check("an SDR desktop's floor is named as the panel's own",
            sdrFloor.StartsWith("the panel's own ") && sdrFloor.EndsWith(":1"), sdrFloor);
        Check("the SDR floor quotes the ratio the panel's pair makes",
            sdrFloor.Contains(DisplayHdrService.Ratio(465_000)), sdrFloor);
        var hdrFloor = DisplayHdrService.FloorSource(hdrAuto);
        Check("an HDR desktop's floor is named as nominal",
            hdrFloor.StartsWith("nominal ") && hdrFloor.Contains("800,000"), hdrFloor);
        Check("a typed floor is named as typed",
            DisplayHdrService.FloorSource(manual) == "typed",
            DisplayHdrService.FloorSource(manual));
        Check("an infinite contrast prints as the word, not a number",
            DisplayHdrService.Ratio(double.PositiveInfinity) == "infinite",
            DisplayHdrService.Ratio(double.PositiveInfinity));

        // 0.60.75: the ceiling moved from 2,000 to 10,000 nit, the top of PQ. The
        // 2026 mini-LED sets measure 3,000-4,700 nit in a highlight window, and a
        // 2,000-nit clamp silently threw that peak away.
        var brightPanel = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Auto, 0, 0, Hdr(peak: 4700, black: 0.05));
        Near("a 4,700-nit panel keeps its peak on Auto", brightPanel.PeakNits, 4700, 0.5);
        Check("a 4,700-nit panel is a declared capability, not a clamp",
            brightPanel.PeakSource == HdrCapabilitySource.Edid, Describe(brightPanel));

        var typedBright = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 4200, 0.2, Sdr());
        Near("a typed 4,200-nit peak is kept", typedBright.PeakNits, 4200, 0.5);

        var atCeiling = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 10000, 0.2, Sdr());
        Near("10,000 nit is a peak Manual may claim",
            atCeiling.PeakNits, DisplayHdrService.MaxPeakNits, 0.5);

        // Out of range is not a claim to be clamped, it is a number the user did
        // not mean: the resolver defers to the panel instead of inventing a peak.
        var typedHuge = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, 12000, 0.2, Sdr());
        Check("a peak above the PQ range is not a capability claim",
            typedHuge.PeakSource == HdrCapabilitySource.Edid &&
            Math.Abs(typedHuge.PeakNits - 465) < 0.5,
            Describe(typedHuge));

        // The card's stream: line names the file, not a list of formats: a DV
        // stream reads as DV over its PQ base, and a PQ file without DV metadata
        // reads HDR10 even when it also carries HDR10+ metadata - which nothing
        // exposes, so the base layer is what is named.
        Check("a Dolby Vision stream is named over its PQ base",
            HdrCorrectionService.DescribeStream("dolbyvision", "pq", "bt.2020")
                == "Dolby Vision · PQ · BT.2020",
            HdrCorrectionService.DescribeStream("dolbyvision", "pq", "bt.2020"));
        Check("a PQ stream without DV metadata reads HDR10",
            HdrCorrectionService.DescribeStream("bt.2020-ncl", "pq", "bt.2020")
                == "HDR10 · PQ · BT.2020",
            HdrCorrectionService.DescribeStream("bt.2020-ncl", "pq", "bt.2020"));
        Check("an HLG stream is named HLG once",
            HdrCorrectionService.DescribeStream("bt.2020-ncl", "arib-std-b67", "bt.2020")
                == "HLG · BT.2020",
            HdrCorrectionService.DescribeStream("bt.2020-ncl", "arib-std-b67", "bt.2020"));
        Check("an SDR stream carries no transfer token",
            HdrCorrectionService.DescribeStream("bt.709", "bt.1886", "bt.709")
                == "SDR · BT.709",
            HdrCorrectionService.DescribeStream("bt.709", "bt.1886", "bt.709"));
        Check("no stream tags means no stream line",
            HdrCorrectionService.DescribeStream("", "", "") == string.Empty);

        var absurdEdid = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Auto, 0, 0, Hdr(peak: 20000, black: 0.05));
        Check("an EDID peak above the PQ range is rejected",
            absurdEdid.PeakSource == HdrCapabilitySource.Baseline,
            Describe(absurdEdid));
    }

    /// <summary>
    /// The calibration card is 908 DIP tall, which does not fit a 1080p laptop at
    /// 150 % (a 672 DIP work area), so the window is clamped and its ramps give
    /// way; "Done" used to end up below the bottom edge (0.60.75).
    /// </summary>
    private static void CalibrationFitRules()
    {
        Group("Calibration card fit");

        var (width, height) = CalibrationFit.Size(920, 908, 1280, 672);
        Check("a 1080p work area at 150 % shortens the card",
            height <= 672 - CalibrationFit.Edge * 2 + 0.001 && width == 920,
            $"{width}x{height}");

        var (left, top) = CalibrationFit.Position(
            width, height, 0, 0, 1280, 672, 0, 0, 1280, 632);
        Check("the shortened card sits inside the work area",
            left >= CalibrationFit.Edge - 0.001 && top >= CalibrationFit.Edge - 0.001 &&
            left + width <= 1280 - CalibrationFit.Edge + 0.001 &&
            top + height <= 672 - CalibrationFit.Edge + 0.001,
            $"{left},{top} {width}x{height}");

        var (leftOff, topOff) = CalibrationFit.Position(
            920, 908, 0, 0, 1920, 1040, -200, -300, 2600, 1500);
        Check("an owner larger than the screen cannot push the card off it",
            leftOff >= CalibrationFit.Edge - 0.001 && topOff >= CalibrationFit.Edge - 0.001 &&
            leftOff + 920 <= 1920 - CalibrationFit.Edge + 0.001 &&
            topOff + 908 <= 1040 - CalibrationFit.Edge + 0.001,
            $"{leftOff},{topOff}");

        var (bigWidth, bigHeight) = CalibrationFit.Size(920, 908, 2560, 1392);
        Check("a large work area keeps the card at its designed size",
            bigWidth == 920 && bigHeight == 908, $"{bigWidth}x{bigHeight}");

        // The card used to be sized to SystemParameters.WorkArea, the primary
        // display only, so a player on a 1080p second screen was fitted to a work
        // area it was not on (0.60.75). A monitor rect arrives in device pixels at
        // its own origin; 1920x1040 px is 1536x832 DIP at 125 % and starts at
        // x=1536, not at 0.
        var second = CalibrationFit.ToDip(
            new CalibrationFit.WorkArea(1920, 0, 1920, 1040), 1.25, 1.25);
        Check("a second monitor's work area is measured in its own DIP",
            Math.Abs(second.Left - 1536) < 0.001 &&
            Math.Abs(second.Width - 1536) < 0.001 &&
            Math.Abs(second.Height - 832) < 0.001,
            $"{second.Left},{second.Top} {second.Width}x{second.Height}");

        var (secondWidth, secondHeight) = CalibrationFit.Size(920, 908, second.Width, second.Height);
        Check("a 1080p second monitor at 125 % shortens the card",
            secondWidth == 920 && secondHeight <= 832 - CalibrationFit.Edge * 2 + 0.001,
            $"{secondWidth}x{secondHeight}");

        var (secondLeft, secondTop) = CalibrationFit.Position(
            secondWidth, secondHeight,
            second.Left, second.Top, second.Width, second.Height,
            1536, 0, 1536, 984);
        Check("the card lands on the second monitor, not the primary",
            secondLeft >= second.Left + CalibrationFit.Edge - 0.001 &&
            secondTop >= second.Top + CalibrationFit.Edge - 0.001 &&
            secondLeft + secondWidth <= second.Left + second.Width - CalibrationFit.Edge + 0.001 &&
            secondTop + secondHeight <= second.Top + second.Height - CalibrationFit.Edge + 0.001,
            $"{secondLeft},{secondTop} {secondWidth}x{secondHeight}");

        // A 1080p monitor at 100 % is 1920x1040 DIP, which the card still fits in:
        // the shrink is only owed to scaling, and claiming otherwise would size the
        // card down on a screen that has room for it.
        var (plainWidth, plainHeight) = CalibrationFit.Size(920, 908, 1920, 1040);
        Check("a 1080p monitor at 100 % keeps the card at its designed height",
            plainWidth == 920 && plainHeight == 908, $"{plainWidth}x{plainHeight}");

        // A second monitor hanging left of the primary has a negative origin, so the
        // card must be placed from that offset rather than pushed back to the primary.
        var leftOfPrimary = CalibrationFit.ToDip(
            new CalibrationFit.WorkArea(-1920, 0, 1920, 1040), 1.0, 1.0);
        var (offLeft, offTop) = CalibrationFit.Position(
            920, 908, leftOfPrimary.Left, leftOfPrimary.Top, leftOfPrimary.Width, leftOfPrimary.Height,
            -1920, 0, 1920, 1040);
        Check("a monitor left of the primary keeps the card on its negative side",
            offLeft < 0 && offLeft >= -1920 + CalibrationFit.Edge - 0.001 &&
            offLeft + 920 <= CalibrationFit.Edge + 0.001 &&
            offTop >= CalibrationFit.Edge - 0.001,
            $"{offLeft},{offTop}");
    }

    private static DisplayHdrState Sdr(double peak = 465, double black = 0.001) => new(
        Known: true, Supported: true, Enabled: false, BitsPerColorChannel: 8,
        SdrWhiteNits: 80, MonitorName: "M32UC",
        DevicePath: @"\\?\DISPLAY#GSM5B11#5&1", EdidPeakNits: peak, EdidBlackNits: black);

    private static DisplayHdrState Hdr(double peak = 465, double black = 0.001) => new(
        Known: true, Supported: true, Enabled: true, BitsPerColorChannel: 10,
        SdrWhiteNits: 360, MonitorName: "M32UC",
        DevicePath: @"\\?\DISPLAY#GSM5B11#5&1", EdidPeakNits: peak, EdidBlackNits: black);

    private static string Describe(DisplayCapability capability) =>
        $"{capability.PeakNits:0} nit / {capability.BlackNits:0.####} nit / " +
        $"{(double.IsPositiveInfinity(capability.Contrast) ? "inf" : capability.Contrast.ToString("0"))}" +
        $" ({DisplayCapability.SourceLabel(capability.PeakSource)}," +
        $"{DisplayCapability.SourceLabel(capability.BlackSource)})";

    // ------------------------------------------------------------------
    // Frame-generation planning
    // ------------------------------------------------------------------

    private static void FramePlanRules()
    {
        Group("Frame generation");

        var hz60 = FrameGenerationPlanner.GetRatePresets(23.976, 60);
        Check("a 60 Hz panel offers 2x and Match Hz for 24p",
            hz60.Count == 2 &&
            hz60[0].Preset == FrameRatePreset.Double &&
            hz60[1].Preset == FrameRatePreset.MatchHz,
            string.Join(", ", hz60.Select(option => option.Preset)));
        Near("2x of 23.976 is 47.952 fps", hz60[0].Rate, 47.952, 0.01);

        var hz144 = FrameGenerationPlanner.GetRatePresets(23.976, 144);
        Check("a 144 Hz panel offers 2x, 3x and 4x",
            hz144.Count == 3 && hz144[^1].Preset == FrameRatePreset.Quadruple,
            string.Join(", ", hz144.Select(option => option.Preset)));

        Check("60 fps on a 60 Hz panel generates nothing",
            FrameGenerationPlanner.GetRatePresets(60, 60).Count == 0);
        Check("no source rate leaves Match Hz only",
            FrameGenerationPlanner.GetRatePresets(0, 60)
                is [{ Preset: FrameRatePreset.MatchHz }]);

        var plan = FrameGenerationPlanner.Create(
            23.976, 60, FrameGenerationMode.Advanced, advancedAvailable: true,
            rifeScale: 0.6, ratePreset: FrameRatePreset.Double);
        Check("the advanced plan presents at 2x",
            plan.Mode == FrameGenerationMode.Advanced &&
            Math.Abs(plan.DisplayFps - 47.952) < 0.01,
            plan.DetailLabel);
        Check("the plan reports the source multiple", plan.SourceMultiple == 2);
        Check("0.6x clamps onto the slider grid",
            plan.RifeScale is > 0.5 and <= 1.0, plan.RifeScale.ToString("0.00"));

        var unavailable = FrameGenerationPlanner.Create(
            23.976, 60, FrameGenerationMode.Advanced, advancedAvailable: false);
        Check("an unavailable generator plays source frames",
            unavailable.Mode == FrameGenerationMode.Off &&
            !string.IsNullOrEmpty(unavailable.Note),
            unavailable.Note ?? "(no note)");

        var fallback = FrameGenerationPlanner.ResolvePreset(
            FrameGenerationPlanner.GetRatePresets(30, 90),
            FrameRatePreset.Quadruple, 30, 90);
        Check("an unofferable preset falls to the nearest rate",
            fallback.Preset == FrameRatePreset.Triple, fallback.Preset.ToString());
    }

    // ------------------------------------------------------------------
    // Export container compatibility
    // ------------------------------------------------------------------

    private static void ExportRules()
    {
        Group("Export containers");

        Check("Google VP9 normalises to vp9",
            ExportFormats.NormalizeSourceCodec("Google VP9") == "vp9",
            ExportFormats.NormalizeSourceCodec("Google VP9"));
        Check("hevc (Main 10) normalises to hevc",
            ExportFormats.NormalizeSourceCodec("hevc (Main 10)") == "hevc");
        Check("AV1 (dav1d) normalises to av1",
            ExportFormats.NormalizeSourceCodec("AV1 (dav1d)") == "av1");

        Check("MP4 can remux VP9",
            ExportFormats.CanStreamCopy(ExportFormat.Mp4, "Google VP9"));
        Check("WebM refuses HEVC even as a remux",
            !ExportFormats.CanStreamCopy(ExportFormat.WebM, "hevc (Main 10)"));
        Check("MKV can remux anything",
            ExportFormats.CanStreamCopy(ExportFormat.Mkv, "mystery-codec"));
        Check("WebM does not carry H.264",
            !ExportFormats.Supports(ExportFormat.WebM, ExportCodec.H264));
        Check("a GIF is never a stream copy",
            !ExportFormats.CanStreamCopy(ExportFormat.Gif, "h264"));
    }

    // ------------------------------------------------------------------
    // HDR transfer detection
    // ------------------------------------------------------------------

    private static void HdrTransferRules()
    {
        Group("HDR transfer");

        Check("PQ is HDR", HdrCorrectionService.IsHdrTransfer("pq"));
        Check("ST 2084 is HDR", HdrCorrectionService.IsHdrTransfer("st2084"));
        Check("HLG is HDR", HdrCorrectionService.IsHdrTransfer("arib-std-b67"));
        Check("bt.709 is SDR", !HdrCorrectionService.IsHdrTransfer("bt.709"));
        Check("a missing transfer is SDR", !HdrCorrectionService.IsHdrTransfer(null));
    }

    // ------------------------------------------------------------------
    // Calibration mapping
    // ------------------------------------------------------------------

    private static void CalibrationRules()
    {
        Group("Calibration mapping");

        Near("PQ(10000 nit) is full scale", CalibrationMapping.Pq(10000), 1, 1e-6);
        Near("PQ(1000 nit) is 0.7518", CalibrationMapping.Pq(1000), 0.7518, 0.002);
        Near("PQ(100 nit) is 0.5081", CalibrationMapping.Pq(100), 0.5081, 0.002);

        Check("nothing below the floor survives",
            CalibrationMapping.Code10(0.05, 0.2, 465) == 0);
        Check("the floor itself is black",
            CalibrationMapping.Code10(0.2, 0.2, 465) == 0);
        Check("the peak is full code",
            CalibrationMapping.Code10(465, 0.2, 465) == CalibrationMapping.Code10Max);
        Check("above the peak clips",
            CalibrationMapping.Code10(4000, 0.2, 465) == CalibrationMapping.Code10Max);
        // The floor is the screen's black, so the range starts there: a step a
        // hundredth of a nit above it must be black, not its absolute PQ code.
        Check("a step just above the floor is still black",
            CalibrationMapping.Code10(0.05, 0.0499, 465) == 0,
            CalibrationMapping.Code10(0.05, 0.0499, 465).ToString());
        Check("the floor is subtracted rather than ignored",
            CalibrationMapping.Code10(0.05, 0, 465) > CalibrationMapping.Code10(0.05, 0.0499, 465),
            $"{CalibrationMapping.Code10(0.05, 0, 465)} against {CalibrationMapping.Code10(0.05, 0.0499, 465)}");
        var lowered = new[] { 0.05, 0.04, 0.03, 0.02, 0.01, 0.0 };
        var floorCodes = lowered
            .Select(floor => CalibrationMapping.Code10(0.05, floor, 465))
            .ToArray();
        // Lowering the floor opens the range, so the same 0.05 nit step climbs
        // from black to a visible grey instead of appearing in one jump.
        Check("one step brightens as the floor falls, without a jump",
            floorCodes.Zip(floorCodes.Skip(1)).All(pair => pair.Second >= pair.First) &&
            floorCodes[0] == 0,
            string.Join(" ", floorCodes));

        var steps = new[] { 0.2, 0.5, 1, 2, 4, 8, 100, 465 };
        var codes = steps
            .Select(nits => CalibrationMapping.Code10(nits, 0.2, 465))
            .ToArray();
        Check("the reference ramp only rises",
            codes.Zip(codes.Skip(1)).All(pair => pair.Second >= pair.First),
            string.Join(" ", codes));

        Check("the pipeline line names the peak code",
            CalibrationMapping.Describe(0.2, 465).Contains("465→1023", StringComparison.Ordinal),
            CalibrationMapping.Describe(0.2, 465));
    }

    // ------------------------------------------------------------------
    // Sharpening strength, SDR and PQ
    // ------------------------------------------------------------------

    private static void SharpnessRules()
    {
        Group("Sharpening");

        Near("slider 0 is a bypass",
            UpscaleShaderService.SharpnessPercentToCurveHeight(0), 0, 1e-9);
        Near("slider 50 is curve 1.5",
            UpscaleShaderService.SharpnessPercentToCurveHeight(50), 1.5, 1e-9);
        Near("slider 100 is curve 3",
            UpscaleShaderService.SharpnessPercentToCurveHeight(100), 3, 1e-9);
        Near("out-of-range sliders clamp",
            UpscaleShaderService.SharpnessPercentToCurveHeight(140), 3, 1e-9);

        Near("PQ scaling is the floor at 0.2 nit",
            UpscaleShaderService.PqStrengthScale(0.2),
            UpscaleShaderService.PqStrengthFloor, 1e-9);
        Near("PQ scaling holds its floor below the knee",
            UpscaleShaderService.PqStrengthScale(0.1),
            UpscaleShaderService.PqStrengthFloor, 1e-9);
        Near("PQ scaling is full strength at 1 nit",
            UpscaleShaderService.PqStrengthScale(1.0), 1, 1e-9);
        Near("PQ scaling stays full above the knee",
            UpscaleShaderService.PqStrengthScale(100), 1, 1e-9);
        Check("PQ scaling rises through the knee",
            UpscaleShaderService.PqStrengthScale(0.3) <
            UpscaleShaderService.PqStrengthScale(0.6) &&
            UpscaleShaderService.PqStrengthScale(0.6) < 1,
            $"{UpscaleShaderService.PqStrengthScale(0.3):0.###} then " +
            $"{UpscaleShaderService.PqStrengthScale(0.6):0.###}");
    }

    // ------------------------------------------------------------------
    // Sharpening Auto
    // ------------------------------------------------------------------

    private static void SharpenLevelRules()
    {
        Group("Sharpening level");

        Near("1080p on a 4K output is a 2x ratio",
            SharpenTuning.ScaleRatio(1920, 1080, 3840, 2160), 2, 1e-9);
        Near("the smaller axis decides, as the shader does",
            SharpenTuning.ScaleRatio(1920, 800, 3840, 2160), 2, 1e-9);
        Near("unknown geometry is no upscale",
            SharpenTuning.ScaleRatio(0, 0, 3840, 2160), 1, 1e-9);
        Near("a smaller output is no upscale",
            SharpenTuning.ScaleRatio(3840, 2160, 1920, 1080), 0.5, 1e-9);

        Near("a generator's render scale is part of the delivered size",
            SharpenTuning.DeliveredRatio(3840, 2160, 0.65, 3840, 2160), 1 / 0.65, 1e-9);
        Check("a 4K title generated at 0.65x does run ArtCNN",
            SharpenTuning.ArtCnnRuns(
                SharpenTuning.DeliveredRatio(3840, 2160, 0.65, 3840, 2160)));
        Near("a full-size generated frame is still a 1x picture",
            SharpenTuning.DeliveredRatio(3840, 2160, 1.0, 3840, 2160), 1, 1e-9);
        Near("a missing or overlarge render scale means full size",
            SharpenTuning.DeliveredRatio(1920, 1080, 0, 1920, 1080), 1, 1e-9);
        Near("a render scale above 1 is clamped to the source",
            SharpenTuning.DeliveredRatio(1920, 1080, 1.4, 1920, 1080), 1, 1e-9);
        Check("the compensation applies behind frame generation too",
            SharpenTuning.Resolve(80,
                SharpenTuning.DeliveredRatio(3840, 2160, 0.65, 3840, 2160)) == 60,
            $"80 -> {SharpenTuning.Resolve(80, SharpenTuning.DeliveredRatio(3840, 2160, 0.65, 3840, 2160))}");

        Check("ArtCNN runs above its 1.3 guard", SharpenTuning.ArtCnnRuns(1.31));
        Check("ArtCNN does not run at the guard itself", !SharpenTuning.ArtCnnRuns(1.3));
        Check("ArtCNN does not run at native size", !SharpenTuning.ArtCnnRuns(1.0));

        Check("an upscaled title takes the measured 0.75",
            SharpenTuning.Resolve(80, 2.0) == 60,
            $"80 -> {SharpenTuning.Resolve(80, 2.0)}");
        Check("the compensation follows the slider, not a fixed number",
            SharpenTuning.Resolve(100, 2.0) == 75,
            $"100 -> {SharpenTuning.Resolve(100, 2.0)}");
        Check("a native-size title keeps its slider exactly",
            SharpenTuning.Resolve(80, 1.0) == 80 && SharpenTuning.Resolve(100, 1.0) == 100);
        Check("a title below the 1.3 guard keeps its slider",
            SharpenTuning.Resolve(80, 1.2) == 80);
        Check("a bypassed slider stays at zero", SharpenTuning.Resolve(0, 2.0) == 0);
        Check("a slider above range clamps before scaling",
            SharpenTuning.Resolve(140, 2.0) == 75,
            $"140 -> {SharpenTuning.Resolve(140, 2.0)}");
        Check("there is no way to ask for the uncompensated curve",
            SharpenTuning.Resolve(80, 2.0) == 60 && SharpenTuning.Resolve(60, 2.0) == 45,
            $"60 -> {SharpenTuning.Resolve(60, 2.0)}");
        Check("the log line names the compensation",
            SharpenTuning.Describe(80, 2.0).Contains("0.75") &&
            SharpenTuning.Describe(80, 2.0).Contains("60"),
            SharpenTuning.Describe(80, 2.0));
    }

    // ------------------------------------------------------------------
    // Folder navigation
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // Deband tier
    // ------------------------------------------------------------------

    private static void DebandRules()
    {
        Group("Deband tier");

        var eight = DebandTuning.Resolve(8, enabled: true);
        Check("an 8-bit file gets the measured four iterations",
            eight.Iterations == 4 && eight.Range == 12 && eight.Threshold == 40,
            eight.Describe());

        var ten = DebandTuning.Resolve(10, enabled: true);
        Check("a 10-bit file gets one iteration",
            ten.Iterations == 1, ten.Describe());
        Check("the 10-bit tier keeps the measured range and threshold",
            ten.Range == 12 && ten.Threshold == 40, ten.Describe());
        Check("a 12-bit file is the same tier",
            DebandTuning.Resolve(12, enabled: true).Iterations == 1);
        Check("an unknown depth is treated as 8-bit",
            DebandTuning.Resolve(0, enabled: true).Iterations == 4);

        var off = DebandTuning.Resolve(10, enabled: false);
        Check("a disabled tier has no iterations", !off.Enabled && off.Iterations == 0);

        Check("yuv420p is 8-bit", DebandTuning.BitDepthOf("yuv420p") == 8);
        Check("yuv420p10 is 10-bit", DebandTuning.BitDepthOf("yuv420p10") == 10);
        Check("p010 is 10-bit", DebandTuning.BitDepthOf("p010") == 10);
        Check("yuv444p12 is 12-bit", DebandTuning.BitDepthOf("yuv444p12") == 12);
        Check("gray10 is 10-bit", DebandTuning.BitDepthOf("gray10") == 10);
        Check("nv12 layout digits are not a depth", DebandTuning.BitDepthOf("nv12") == 8);
        Check("a missing format is 8-bit", DebandTuning.BitDepthOf(null) == 8);
    }

    private static void FolderRules()
    {
        Group("Folder navigation");

        Check("episode 2 sorts before episode 10",
            NaturalNameComparer.Instance.Compare("Show S01E2.mkv", "Show S01E10.mkv") < 0);
        Check("digit runs compare as numbers, not text",
            NaturalNameComparer.Instance.Compare("a9.mkv", "a10.mkv") < 0);
        Check("name order ignores case",
            NaturalNameComparer.Instance.Compare("Alpha.mkv", "beta.mkv") < 0);
        Check("only video containers are neighbours",
            FolderVideos.IsVideo("x.mkv") && FolderVideos.IsVideo("x.MP4") &&
            !FolderVideos.IsVideo("x.srt") && !FolderVideos.IsVideo("x.mp3"));

        var files = new[] { @"C:\media\a.mkv", @"C:\media\b.mkv", @"C:\media\c.mkv" };
        Check("next steps forward", FolderVideos.Sibling(files, files[0], 1) == files[1]);
        Check("previous steps back", FolderVideos.Sibling(files, files[2], -1) == files[1]);
        Check("the first file has no previous", FolderVideos.Sibling(files, files[0], -1) is null);
        Check("the last file has no next", FolderVideos.Sibling(files, files[2], 1) is null);
        Check("a file outside the list has no neighbour",
            FolderVideos.Sibling(files, @"C:\media\zzz.mkv", 1) is null);

        var folder = Path.Combine(Path.GetTempPath(), "savitar-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "Episode 10.mkv"), string.Empty);
            File.WriteAllText(Path.Combine(folder, "Episode 2.mkv"), string.Empty);
            File.WriteAllText(Path.Combine(folder, "notes.txt"), string.Empty);

            var scanned = FolderVideos.Scan(Path.Combine(folder, "Episode 2.mkv"));
            Check("a scan lists only videos, in natural order",
                scanned.Count == 2 &&
                Path.GetFileName(scanned[0]) == "Episode 2.mkv" &&
                Path.GetFileName(scanned[1]) == "Episode 10.mkv",
                string.Join(", ", scanned.Select(Path.GetFileName)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ------------------------------------------------------------------
    // Compute pack
    // ------------------------------------------------------------------

    private static void ComputePackRules()
    {
        Group("Compute pack");

        Check("the GPU vendor picks the runtime",
            ComputePackService.VendorFromId(0x1002) == ComputePackVendor.Amd &&
            ComputePackService.VendorFromId(0x10DE) == ComputePackVendor.Nvidia &&
            ComputePackService.VendorFromId(0x8086) == ComputePackVendor.Intel &&
            ComputePackService.VendorFromId(0) == ComputePackVendor.Unknown);
        Check("AMD gets ROCm, NVIDIA gets CUDA, anything else gets none",
            ComputePackService.EngineFor(ComputePackVendor.Amd) == ComputePackEngine.Rocm &&
            ComputePackService.EngineFor(ComputePackVendor.Nvidia) == ComputePackEngine.Cuda &&
            ComputePackService.EngineFor(ComputePackVendor.Intel) == ComputePackEngine.None &&
            ComputePackService.AssetFor(ComputePackEngine.None) is null);

        var rocm = ComputePackService.AssetFor(ComputePackEngine.Rocm)!;
        var cuda = ComputePackService.AssetFor(ComputePackEngine.Cuda)!;
        Check("both archives are named and hashed as published",
            rocm.FileName == "compute-pack-rocm10.2.zip" &&
            cuda.FileName == "compute-pack-cuda13.zip" &&
            rocm.Sha256.Length == 64 && cuda.Sha256.Length == 64 &&
            rocm.Bytes < int.MaxValue && cuda.Bytes < int.MaxValue &&
            rocm.Bytes > 1_000_000_000 && cuda.Bytes > 1_000_000_000);
        Check("the published size reads in gigabytes",
            ComputePackService.FormatBytes(1_693_727_350) == "1.6 GB" &&
            ComputePackService.FormatBytes(1_912_339_694) == "1.8 GB",
            ComputePackService.FormatBytes(1_693_727_350));

        // The offer is a deny list: only silicon ROCm 10.2 cannot drive is
        // refused, so every card the pack runs on keeps its offer - including
        // one released after this build, which is the case that matters most.
        Check("a Polaris card is not offered the pack",
            !ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x67DF, 2,
                "AMD Radeon RX 580 Series", out var gcn) && gcn.Contains("GCN"),
            gcn);
        Check("the refusal names the card, so a wrong call is reportable",
            !ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x67DF, 2,
                "AMD Radeon RX 580 Series", out var card) && card.Contains("1002:67df"),
            card);
        Check("a Vega card is not offered the pack",
            !ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x687F, 2,
                "AMD Radeon RX Vega 64", out _));
        Check("a Radeon VII is not offered the pack",
            !ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x66AF, 2,
                "AMD Radeon VII", out _));
        Check("an RDNA 1 card is not offered the pack",
            !ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x731F, 2,
                "AMD Radeon RX 5700 XT", out var rdna1) && rdna1.Contains("RDNA 1"),
            rdna1);
        Check("an integrated Radeon is not offered the pack",
            !ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x15D8, 1,
                "AMD Radeon(TM) Graphics", out _));
        Check("a name alone refuses an old card that reported no device id",
            !ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0, 2,
                "AMD Radeon (TM) RX 570 Series", out _));

        Check("an RDNA 2 card is offered the pack",
            ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x73BF, 2,
                "AMD Radeon RX 6800 XT", out _));
        Check("an RDNA 3 card is offered the pack",
            ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x744C, 2,
                "AMD Radeon RX 7900 XTX", out _));
        Check("an RDNA 4 card is offered the pack",
            ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x7550, 2,
                "AMD Radeon RX 9070 XT", out _));
        Check("a Radeon Pro card is offered the pack",
            ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x7448, 2,
                "AMD Radeon Pro W7900", out _));
        Check("an Instinct card is offered the pack",
            ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x740C, 2,
                "AMD Instinct MI250X", out _));
        Check("a card this build has never seen is offered the pack",
            ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0x7F00, 2,
                "AMD Radeon RX 10700 XT", out _));
        Check("a Radeon with nothing reported is offered the pack",
            ComputePackService.PackRunsOn(ComputePackVendor.Amd, 0, 2, "", out _));
        Check("NVIDIA and Intel are never gated by the ROCm list",
            ComputePackService.PackRunsOn(ComputePackVendor.Nvidia, 0x67DF, 2,
                "AMD Radeon RX 580 Series", out _) &&
            ComputePackService.PackRunsOn(ComputePackVendor.Intel, 0x15D8, 1,
                "AMD Radeon(TM) Graphics", out _));

        var folder = Path.Combine(Path.GetTempPath(), "savitar-pack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var pack = Path.Combine(folder, "compute-pack");
            Directory.CreateDirectory(Path.Combine(pack, "torch"));
            Directory.CreateDirectory(Path.Combine(pack, "numpy"));
            Directory.CreateDirectory(Path.Combine(pack, "vsrife", "models"));
            File.WriteAllText(Path.Combine(pack, "torch", "__init__.py"), "");
            File.WriteAllText(Path.Combine(pack, "numpy", "__init__.py"), "");
            File.WriteAllText(Path.Combine(pack, "vsrife", "models", "flownet_v4.25.pkl"), "weights");

            Check("a complete folder counts as installed",
                ComputePackService.LooksInstalled(pack));
            File.Delete(Path.Combine(pack, "vsrife", "models", "flownet_v4.25.pkl"));
            Check("a folder without the 4.25 weights is not",
                !ComputePackService.LooksInstalled(pack));
            File.WriteAllText(Path.Combine(pack, "vsrife", "models", "flownet_v4.25.pkl"), "weights");

            Check("the pack is measured from its files",
                ComputePackService.MeasureFolder(pack) == 7,
                ComputePackService.MeasureFolder(pack).ToString());

            // "Extract here" on the archive inside compute-pack\ leaves a pack
            // one level deeper; that is still an install, not a second download.
            var outer = Path.Combine(folder, "nested");
            var inner = Path.Combine(outer, "compute-pack");
            Directory.CreateDirectory(Path.Combine(inner, "torch"));
            Directory.CreateDirectory(Path.Combine(inner, "numpy"));
            Directory.CreateDirectory(Path.Combine(inner, "vsrife", "models"));
            File.WriteAllText(Path.Combine(inner, "torch", "__init__.py"), "");
            File.WriteAllText(Path.Combine(inner, "numpy", "__init__.py"), "");
            File.WriteAllText(Path.Combine(inner, "vsrife", "models", "flownet_v4.25.pkl"), "x");
            Check("a pack extracted one level too deep is still found",
                string.Equals(ComputePackService.ResolvePackRoot(outer), inner,
                    StringComparison.OrdinalIgnoreCase),
                ComputePackService.ResolvePackRoot(outer) ?? "null");

            // A Program Files install is read-only for a standard user, so the
            // pack has to go to the per-user copy. A path that cannot hold a
            // folder at all stands in for one this process cannot write: the
            // probe fails either way, which is the decision that matters here.
            var notAFolder = Path.Combine(folder, "not-a-folder");
            File.WriteAllText(notAFolder, "x");
            ComputePackService.Refresh();
            var expected = Path.Combine(
                ComputePackService.UserFolder, ComputePackService.InstallSubpath);
            Check("an unwritable install folder sends the pack to AppData",
                string.Equals(ComputePackService.InstallTarget(notAFolder), expected,
                    StringComparison.OrdinalIgnoreCase),
                ComputePackService.InstallTarget(notAFolder));
            ComputePackService.Refresh();
            Check("a writable install folder keeps the pack beside the player",
                string.Equals(
                    ComputePackService.InstallTarget(folder),
                    Path.Combine(folder, ComputePackService.InstallSubpath),
                    StringComparison.OrdinalIgnoreCase),
                ComputePackService.InstallTarget(folder));
            ComputePackService.Refresh();

            // Extraction is the one place a downloaded archive is trusted: it
            // must take the pack and nothing else, and refuse a name that
            // would climb out of the folder.
            var archive = Path.Combine(folder, "pack.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(
                       archive, System.IO.Compression.ZipArchiveMode.Create))
            {
                void Add(string name, string body)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                    writer.Write(body);
                }

                Add("compute-pack/marker.txt", "pack");
                Add("LICENSES/note.txt", "law");
                Add("unrelated/exe.txt", "not ours");
            }

            var destination = Path.Combine(folder, "installed");
            ComputePackService.Extract(archive, destination);
            Check("extraction takes the pack and the licences only",
                File.Exists(Path.Combine(destination, "compute-pack", "marker.txt")) &&
                File.Exists(Path.Combine(destination, "LICENSES", "note.txt")) &&
                !Directory.Exists(Path.Combine(destination, "unrelated")));

            var hostile = Path.Combine(folder, "hostile.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(
                       hostile, System.IO.Compression.ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(zip.CreateEntry(
                    "compute-pack/../../escaped.txt").Open());
                writer.Write("no");
            }

            var refused = false;
            try
            {
                ComputePackService.Extract(hostile, Path.Combine(folder, "hostile"));
            }
            catch (InvalidDataException)
            {
                refused = true;
            }

            Check("an archive entry that escapes the folder is refused", refused);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ------------------------------------------------------------------
    // Compute pack download
    // ------------------------------------------------------------------

    /// <summary>Returns its bytes once, then never completes another read.</summary>
    private sealed class StallingStream : Stream
    {
        private readonly byte[] _first;
        private bool _served;

        public StallingStream(byte[] first) => _first = first;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_served)
            {
                _served = true;
                _first.CopyTo(buffer);
                return ValueTask.FromResult(_first.Length);
            }

            return new ValueTask<int>(
                Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => 0, TaskScheduler.Default));
        }
    }

    private static void ComputePackDownloadRules()
    {
        Group("Compute pack download");

        static bool HealthyCopy()
        {
            var payload = new byte[2 * 1024 * 1024 + 7];
            Random.Shared.NextBytes(payload);
            using var source = new MemoryStream(payload);
            using var destination = new MemoryStream();

            var copied = ComputePackService.CopyWithStallAsync(
                    source, destination, payload.Length, null, TimeSpan.FromSeconds(2))
                .GetAwaiter().GetResult();

            return copied == payload.Length &&
                   destination.Length == payload.Length &&
                   destination.ToArray().SequenceEqual(payload);
        }

        static bool StopsAStalledCopy()
        {
            // The point of the bound: without it this call never returns, and the
            // row says "Downloading" until the app is restarted.
            using var source = new StallingStream(new byte[1024]);
            using var destination = new MemoryStream();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                ComputePackService.CopyWithStallAsync(
                        source, destination, 4096, null, TimeSpan.FromMilliseconds(250))
                    .GetAwaiter().GetResult();
                return false;
            }
            catch (IOException ex)
            {
                return ex.Message.Contains("stalled", StringComparison.OrdinalIgnoreCase) &&
                       watch.Elapsed < TimeSpan.FromSeconds(10);
            }
        }

        static bool StopsOnCancel()
        {
            using var source = new StallingStream(new byte[1024]);
            using var destination = new MemoryStream();
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try
            {
                ComputePackService.CopyWithStallAsync(
                        source, destination, 4096, null, TimeSpan.FromSeconds(5), cancel.Token)
                    .GetAwaiter().GetResult();
                return false;
            }
            catch (OperationCanceledException)
            {
                return destination.Length == 0;
            }
        }

        Check("a healthy download copies every byte", HealthyCopy());
        Check("a download that stops sending is stopped by the timeout", StopsAStalledCopy());
        Check("a cancelled download stops before writing anything", StopsOnCancel());
        Check("the stall bound is stated in the service, not the UI",
            ComputePackService.StallTimeout >= TimeSpan.FromSeconds(10) &&
            ComputePackService.StallTimeout <= TimeSpan.FromMinutes(2));
    }

    // ------------------------------------------------------------------
    // Frame engine
    // ------------------------------------------------------------------

    private static void FrameEngineRules()
    {
        Group("Frame engine");

        static ComputePackState Pack(bool installed, ComputePackEngine gpu,
            ComputePackEngine runtime) => new(
            true, ComputePackVendor.Amd, gpu, "gpu", "C:\\player\\compute-pack",
            installed, "headline", "detail", null, false, runtime);

        var empty = Pack(false, ComputePackEngine.Rocm, ComputePackEngine.None);
        var rocmOnAmd = Pack(true, ComputePackEngine.Rocm, ComputePackEngine.Rocm);
        var rocmOnNvidia = Pack(true, ComputePackEngine.Cuda, ComputePackEngine.Rocm);

        Check("Auto with no pack runs Vulkan",
            FrameEngineResolver.Resolve(FrameEngine.Auto, empty) is
                { Engine: FrameEngine.Vulkan, Note: null });
        Check("a new install lands on the pack, not Vulkan",
            FrameEngineResolver.Resolve(FrameEngine.Auto, rocmOnAmd) is
                { Engine: FrameEngine.Torch, Runtime: ComputePackEngine.Rocm, Label: "ROCm 10.2" });
        Check("an explicit Vulkan pick is the fallback and is kept",
            FrameEngineResolver.Resolve(FrameEngine.Vulkan, rocmOnAmd) is
                { Engine: FrameEngine.Vulkan, Note: null });
        Check("asking for the pack without one explains the Vulkan fallback",
            FrameEngineResolver.Resolve(FrameEngine.Torch, empty) is
                { Engine: FrameEngine.Vulkan, Note: not null });
        Check("a pack for the other vendor does not run and says so",
            FrameEngineResolver.Resolve(FrameEngine.Auto, rocmOnNvidia) is
                { Engine: FrameEngine.Vulkan, Note: not null });
        // Scene cuts on the pack engine must come from the player's own detector.
        // The alternative was bundling the miscfilters plugin for one property
        // (see docs/history/171-0.50.41.md); this is the guard that keeps the
        // filter from depending on a plugin the runtime does not ship.
        var torchScript = RifeFrameGenerator.BuildTorchScript(
            new RifeTuning(0.65, 4, -1), 60, 23.976, "bt709", "limited", 0, @"C:\pack");
        var vulkanScript = RifeFrameGenerator.BuildScript(
            new RifeTuning(0.65, 4, -1), 60, 23.976, "bt709", "limited");
        Check("the pack engine marks cuts itself instead of importing a plugin",
            torchScript.Contains("_SceneChangeNext", StringComparison.Ordinal) &&
            torchScript.Contains("sc_threshold=None", StringComparison.Ordinal) &&
            !torchScript.Contains(".misc.", StringComparison.Ordinal));
        Check("both engines detect cuts with the same thresholds",
            torchScript.Contains("CUT_FLOOR = 0.15", StringComparison.Ordinal) &&
            torchScript.Contains("CUT_RATIO = 0.5", StringComparison.Ordinal) &&
            torchScript.Contains("CUT_ALWAYS = 0.35", StringComparison.Ordinal) &&
            vulkanScript.Contains("CUT_FLOOR = 0.15", StringComparison.Ordinal) &&
            vulkanScript.Contains("CUT_ALWAYS = 0.35", StringComparison.Ordinal));

        // The pack engine runs on PyTorch's own device list, which does not
        // match the Vulkan ordinal the plan pins. The script has to be handed
        // both the ordinal and the card's name instead of assuming device 0.
        var pinned = new VulkanDeviceInfo(
            1, "AMD Radeon RX 7900 XTX (RADV NAVI31)", 2, 24UL << 30, 16, 0x00401000,
            0x1002, 0x744C, 0, 3, 0, 0);
        var pinnedScript = RifeFrameGenerator.BuildTorchScript(
            new RifeTuning(0.65, 4, 2), 60, 23.976, "bt709", "limited", 0, @"C:\pack", pinned);
        Check("the pack script is told which device the plan pinned",
            pinnedScript.Contains("PLAN_DEVICE_INDEX = 2", StringComparison.Ordinal) &&
            pinnedScript.Contains(
                "PLAN_DEVICE_NAME = \"AMD Radeon RX 7900 XTX (RADV NAVI31)\"",
                StringComparison.Ordinal));
        Check("the pack script is given the PCI address, not just a name",
            pinnedScript.Contains("VENDOR_ID = 4098", StringComparison.Ordinal) &&
            pinnedScript.Contains("DEVICE_ID = 29772", StringComparison.Ordinal) &&
            pinnedScript.Contains("PCI_BUS = 3", StringComparison.Ordinal) &&
            pinnedScript.Contains("PCI_DEVICE = 0", StringComparison.Ordinal) &&
            pinnedScript.Contains("PLAN_IS_DISCRETE = True", StringComparison.Ordinal));
        Check("the PCI address is tried before any name",
            pinnedScript.IndexOf("if _pci_of(i) == plan_pci", StringComparison.Ordinal) <
            pinnedScript.IndexOf("if _same_device(wanted", StringComparison.Ordinal));
        // A `torch` imported inside the resolver is local to it, so every helper
        // raised NameError and the match fell through to the ordinal without a
        // word. The import belongs at module level, before the helpers.
        Check("the pack script imports torch where its helpers can see it",
            pinnedScript.Contains("\nimport torch\n", StringComparison.Ordinal) &&
            pinnedScript.IndexOf("import torch", StringComparison.Ordinal) <
            pinnedScript.IndexOf("def _props(", StringComparison.Ordinal));

        Check("an integrated device never stands in for a discrete plan",
            pinnedScript.Contains(
                "if PLAN_IS_DISCRETE and _is_integrated(i) is True:",
                StringComparison.Ordinal));
        Check("the pack script never hardcodes torch device 0",
            !pinnedScript.Contains("device_index=0", StringComparison.Ordinal) &&
            pinnedScript.Contains("device_index=_rife_device_index", StringComparison.Ordinal));
        // A pack that loaded but cannot answer for a device is not a licence to
        // run on device 0: frames appear, nothing in the log says which card
        // made them, and the wrong GPU's error is never seen. Refuse, loudly.
        Check("the pack script refuses when torch lists no device",
            pinnedScript.Contains("refusing to run on device 0", StringComparison.Ordinal) &&
            pinnedScript.Contains(
                "raise RuntimeError(\"rife torch: no CUDA/HIP device to run on\")",
                StringComparison.Ordinal) &&
            !pinnedScript.Contains("torch reports no device; using 0", StringComparison.Ordinal));
        Check("the pack script refuses when torch describes none of its devices",
            pinnedScript.Contains("if not any(answered):", StringComparison.Ordinal) &&
            pinnedScript.Contains(
                "raise RuntimeError(\"rife torch: no device could be identified\")",
                StringComparison.Ordinal));
        // "AMD Radeon(TM) Graphics" cut at the first "(" leaves "AMD Radeon", a
        // prefix of every AMD discrete card, so the iGPU matched before the dGPU
        // on an AMD laptop with both. Only a trailing driver parenthetical goes.
        Check("the pack script does not match a device by name prefix",
            !pinnedScript.Contains("wanted in have", StringComparison.Ordinal) &&
            pinnedScript.Contains("_same_device(wanted", StringComparison.Ordinal) &&
            pinnedScript.Contains("rpartition(\"(\")", StringComparison.Ordinal));
        Check("an integrated AMD name keeps its own words",
            pinnedScript.Contains(".replace(\"(tm)\", \" \")", StringComparison.Ordinal) &&
            pinnedScript.Contains("if len(at) < 2:", StringComparison.Ordinal));

        Check("a device name cannot break out of its Python literal",
            RifeFrameGenerator.BuildTorchScript(
                    new RifeTuning(0.65, 4, 0), 60, 23.976, "bt709", "limited", 0, @"C:\pack",
                    new VulkanDeviceInfo(0, "Card \"X\" \\ 2", 2, 0, 0, 0, 0x1002, 0x1, 0, 0, 0, 0))
                .Contains("PLAN_DEVICE_NAME = \"Card \\\"X\\\" \\\\ 2\"", StringComparison.Ordinal));

        Check("the install label follows the runtime, not the GPU",
            ComputePackService.EngineLabelOf(ComputePackEngine.Cuda) == "CUDA 13" &&
            ComputePackService.EngineLabelOf(ComputePackEngine.None) == "PyTorch");

        Check("the panel rate from film snaps to a factor vsrife can build",
            RifeFrameGenerator.TorchFactor(60, 23.976) == (5, 2));
        Check("whole-number rates stay whole numbers",
            RifeFrameGenerator.TorchFactor(48, 24) == (2, 1) &&
            RifeFrameGenerator.TorchFactor(120, 30) == (4, 1) &&
            RifeFrameGenerator.TorchFactor(23.976 * 3, 23.976) == (3, 1));
        Check("pal film matches 60 exactly rather than roughly",
            RifeFrameGenerator.TorchFactor(60, 25) == (12, 5));
        Check("a ratio no simple factor fits keeps the doubling",
            RifeFrameGenerator.TorchFactor(31.7, 23.976) == (2, 1));

        // Concurrent frames come from the card now: 12 in one CUDA module on a
        // 7.8 GB RTX 3070 Ti is what hung mpv and then killed it on 2026-11-27.
        static VulkanDeviceInfo Card(ulong bytes) => new(
            0, "Card", 2, bytes, 16, 0x00401000, 0x1002, 0x744C, 0, 3, 0, 0);
        Check("a 24 GB card keeps twelve frames in flight",
            RifeFrameGenerator.ConcurrentFramesFor(Card(24UL << 30)) == 12);
        Check("16 GB is still twelve",
            RifeFrameGenerator.ConcurrentFramesFor(Card(16UL << 30)) == 12);
        Check("a 12 GB card gets eight",
            RifeFrameGenerator.ConcurrentFramesFor(Card(12UL << 30)) == 8);
        Check("the tester's 7.8 GB card gets four",
            RifeFrameGenerator.ConcurrentFramesFor(Card(7_857_512_448)) == 4);
        Check("an unmeasured card keeps the old default rather than guessing",
            RifeFrameGenerator.ConcurrentFramesFor(null) == 12 &&
            RifeFrameGenerator.ConcurrentFramesFor(Card(0)) == 12);

        // The dump WER writes lands after the report is written; the watcher is
        // what makes the report name it, so an access violation can be told apart
        // from any other abnormal exit.
        var dumpFolder = Path.Combine(
            Path.GetTempPath(), "savitar-dumpwatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dumpFolder);
        try
        {
            var reportPath = Path.Combine(dumpFolder, "crash-test.txt");
            File.WriteAllText(reportPath, "--- dumps in this folder ---" + Environment.NewLine +
                                          "(none yet)" + Environment.NewLine);
            var oldDump = Path.Combine(dumpFolder, "mpv.exe.111.dmp");
            File.WriteAllText(oldDump, "old");
            CrashDumpService.WatchForDump(
                new CrashReport(reportPath, new[] { oldDump }),
                TimeSpan.FromSeconds(6), dumpFolder);

            var lateDump = Path.Combine(dumpFolder, "mpv.exe.222.dmp");
            Thread.Sleep(400);
            File.WriteAllText(lateDump, "mini dump bytes");

            var named = false;
            for (var i = 0; i < 40 && !named; i++)
            {
                Thread.Sleep(150);
                named = File.ReadAllText(reportPath).Contains(
                    "--- dump appeared ---", StringComparison.Ordinal) &&
                        File.ReadAllText(reportPath).Contains("mpv.exe.222.dmp", StringComparison.Ordinal);
            }

            Check("the report names the dump Windows writes after mpv exits", named);
            Check("a dump that was already there is not claimed as this crash",
                !File.ReadAllText(reportPath).Contains("mpv.exe.111.dmp", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dumpFolder, recursive: true);
        }

        var folder = Path.Combine(Path.GetTempPath(), "savitar-engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "torch", "lib"));
        try
        {
            Check("an unrecognised pack folder is not read as a runtime",
                ComputePackService.RuntimeInFolder(folder) == ComputePackEngine.None);
            File.WriteAllText(Path.Combine(folder, "torch", "lib", "torch_cuda.dll"), "");
            Check("a CUDA pack is recognised from torch's own DLL",
                ComputePackService.RuntimeInFolder(folder) == ComputePackEngine.Cuda);
            Directory.CreateDirectory(Path.Combine(folder, "_rocm_sdk_core"));
            Check("a ROCm pack is recognised from the SDK's own folder",
                ComputePackService.RuntimeInFolder(folder) == ComputePackEngine.Rocm);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ------------------------------------------------------------------
    // Dialogue boost + URLs
    // ------------------------------------------------------------------

    /// <summary>
    /// The downmix that lifts the centre. Measured through mpv's own PCM output
    /// on a 1 kHz tone in FC only: default stereo downmix −24.08 dB, this matrix
    /// −21.07 dB, i.e. +3.0 dB; a back-left-only tone read −27.09 vs −27.10
    /// (unchanged) and an LFE-only one was silent on both, because mpv drops LFE
    /// in its default matrix too (docs/benchmarks/2026-11-25-dialogue-boost.md).
    /// </summary>
    private static void DialogueBoostRules()
    {
        Group("Dialogue boost");

        var six = AudioDsp.DialogueBoostFilter(6);
        Check("5.1 downmixes to stereo with the centre at full level",
            six.Contains("pan=stereo", StringComparison.Ordinal) &&
            six.Contains("1*c2", StringComparison.Ordinal) &&
            six.Contains("0.707*c4", StringComparison.Ordinal) &&
            !six.Contains("c3", StringComparison.Ordinal), six);

        var eight = AudioDsp.DialogueBoostFilter(8);
        Check("7.1 folds both surround pairs and leaves LFE out",
            eight.Contains("0.707*c4", StringComparison.Ordinal) &&
            eight.Contains("0.707*c6", StringComparison.Ordinal) &&
            eight.Contains("1*c2", StringComparison.Ordinal) &&
            !eight.Contains("c3", StringComparison.Ordinal), eight);

        Check("a layout with no centre is left alone",
            AudioDsp.DialogueBoostFilter(1).Length == 0 &&
            AudioDsp.DialogueBoostFilter(2).Length == 0 &&
            AudioDsp.DialogueBoostFilter(0).Length == 0);

        var withBoost = new AppSettings { AudioDialogueBoost = true };
        Check("the boost counts as processing, so the chain is rebuilt",
            AudioDsp.HasProcessing(withBoost, 6));
        Check("the boost reaches the graph for 5.1",
            AudioDsp.BuildGraph(withBoost, 6).Contains("pan=stereo", StringComparison.Ordinal));
        Check("and is absent without it",
            !AudioDsp.BuildGraph(new AppSettings(), 6).Contains("pan=", StringComparison.Ordinal));
        Check("bitstream bypasses the graph, boost or not",
            AudioDsp.BuildGraph(
                new AppSettings { AudioDialogueBoost = true, AudioBitstream = true }, 6).Length == 0);
        Check("a stereo file adds no downmix stage",
            !AudioDsp.BuildGraph(withBoost, 2).Contains("pan=", StringComparison.Ordinal));
    }

    /// <summary>
    /// The speaker selector's layout. It was a one-item list for every film
    /// because the open's probe read mpv's channel count before an audio chain
    /// existed, and a count of zero was treated as a layout; the selector now
    /// falls back to the file's demuxed count, to a count mpv reports later, and
    /// to stereo when nothing is open (2026-12-01).
    /// </summary>
    private static void EqSpeakerLayoutRules()
    {
        Group("EQ speaker layout");

        Check("no channel count still offers Left and Right",
            AudioDsp.LayoutChannels(0) == 2 && AudioDsp.LayoutChannels(-4) == 2);
        Check("a file's own count is the layout",
            AudioDsp.LayoutChannels(1) == 1 &&
            AudioDsp.LayoutChannels(2) == 2 &&
            AudioDsp.LayoutChannels(6) == 6 &&
            AudioDsp.LayoutChannels(8) == 8);
        Check("more channels than 7.1 are clamped to the eight the EQ addresses",
            AudioDsp.LayoutChannels(12) == AudioDsp.MaxChannels);

        var stereo = AudioDsp.ChannelNames(AudioDsp.LayoutChannels(0));
        Check("stereo names Left and Right",
            stereo is ["Left", "Right"], string.Join(",", stereo));

        var surround = AudioDsp.ChannelNames(AudioDsp.LayoutChannels(8));
        Check("7.1 names eight speakers including LFE and the side pair",
            surround.Length == 8 &&
            surround[3] == "LFE" &&
            surround[6] == "Side left" && surround[7] == "Side right",
            string.Join(",", surround));

        var shortNames = AudioDsp.ChannelShortNames(8);
        Check("its short names are the ffmpeg channel tags in order",
            string.Join(",", shortNames) == "FL,FR,FC,LFE,BL,BR,SL,SR",
            string.Join(",", shortNames));

        Check("every 7.1 target is a channel the graph can address",
            Enumerable.Range(0, 8).All(channel =>
                AudioDsp.ParseChannel(AudioDsp.ChannelTarget(channel)) == channel));

        // The graph has to carry a curve for an 8-channel layout, or a speaker
        // picked in the selector would do nothing on a 7.1 film.
        var lfe = new AppSettings { AudioEqChannelBands = new double[AudioDsp.MaxChannels][] };
        lfe.AudioEqChannelBands[3] = [0, 0, 0, 0, 6, 0, 0, 0, 0, 0];
        var graph = AudioDsp.BuildGraph(lfe, 8);
        Check("a curve on LFE becomes an anequalizer entry for c3",
            graph.Contains("c3 f=", StringComparison.Ordinal), graph);
    }

    private static void NetworkUrlRules()
    {
        Group("Network URLs");

        Check("http and https open as streams",
            MediaFormats.IsNetworkUrl("http://example.com/a.mp4") &&
            MediaFormats.IsNetworkUrl("HTTPS://example.com/a.m3u8"));
        Check("streaming protocols are accepted",
            MediaFormats.IsNetworkUrl("rtsp://cam/stream") &&
            MediaFormats.IsNetworkUrl("rtmp://host/live") &&
            MediaFormats.IsNetworkUrl("udp://239.0.0.1:1234") &&
            MediaFormats.IsNetworkUrl("ftp://host/file.mp4"));
        Check("a local path is not a URL",
            !MediaFormats.IsNetworkUrl(@"C:\films\a.mkv") &&
            !MediaFormats.IsNetworkUrl(@"\\server\share\a.mkv"));

        // The title bar and the trim card read the same address and must name it
        // the same way; only the characters a file name can hold differ.
        const string dotManifest = "https://demo.unified-streaming.com/k8s/live/stable/live.isml/.m3u8";
        Check("a manifest with only an extension is named by its host, dots kept",
            StreamNaming.Title(dotManifest) == "demo.unified-streaming.com", StreamNaming.Title(dotManifest));
        Check("the same address becomes a file stem without the dots",
            StreamNaming.FileStem(dotManifest) == "demounified-streamingcom", StreamNaming.FileStem(dotManifest));
        Check("a manifest with a stem is named after it",
            StreamNaming.Title("https://example.com/a/master.m3u8") == "master" &&
            StreamNaming.FileStem("https://example.com/a/master.m3u8") == "master");
        Check("a bare directory is named by its host",
            StreamNaming.Title("https://example.com/") == "example.com");
        Check("an escaped segment is unescaped before it is named",
            StreamNaming.Title("https://example.com/a/Sequence%2001.mp4") == "Sequence01",
            StreamNaming.Title("https://example.com/a/Sequence%2001.mp4"));
        Check("an address with nothing usable still has a name",
            StreamNaming.Title("") == "stream" && StreamNaming.Title("/") == "stream");
        Check("an unsupported or missing scheme is not a URL",
            !MediaFormats.IsNetworkUrl("ftp2://host/a") &&
            !MediaFormats.IsNetworkUrl("example.com/a.mp4") &&
            !MediaFormats.IsNetworkUrl("   "));
        Check("surrounding space does not defeat the scheme test",
            MediaFormats.IsNetworkUrl("  http://example.com/a.mp4  "));
    }

    // ------------------------------------------------------------------
    // Automatic subtitles (speech recognition)
    // ------------------------------------------------------------------

    private static void AsrRules()
    {
        Group("Automatic subtitles");

        // Off is the shipped default: no engine process, no weights read.
        var fresh = new AppSettings();
        Check("automatic subtitles are off on a fresh install", !fresh.AsrEnabled);

        // 0.51-0.55 wrote an AsrTier for a ladder of models that is gone. The key
        // has to be ignored on load instead of aborting every other setting with
        // it, because SettingsService turns a failed load into a full reset.
        var legacy = JsonSerializer.Deserialize<AppSettings>(
            "{\"AsrTier\":\"Best\",\"AsrEnabled\":true}");
        Check("a settings file that names a removed tier still loads",
            legacy is { AsrEnabled: true }, legacy?.ToString());

        // One model (0.54.0): the ladder's top wanted most of a gigabyte of
        // memory for a few points of word error fewer.
        var model = AsrCatalog.Model;
        Check("the shipped model is base.en",
            model.FileName == "ggml-base.en.bin" && model.Id == "base.en");
        Check("the model has a 64-character SHA-256",
            model.Sha256.Length == 64 && model.Sha256.All(Uri.IsHexDigit));
        Check("the model names a weight file",
            model.FileName.EndsWith(".bin", StringComparison.Ordinal) && model.Id.Length > 0);
        Check("the model is the one benchmarked on the GPU", model.VramMb == 147);

        // One core stays with the player: eight threads held all eight physical
        // cores of the measured machine.
        Check("16 threads give the recogniser 7", AsrCatalog.ThreadsFor(16) == 7);
        Check("8 threads give the recogniser 3", AsrCatalog.ThreadsFor(8) == 3);
        Check("2 threads still give the recogniser 1", AsrCatalog.ThreadsFor(2) == 1);
        Check("a single-core machine is not given zero", AsrCatalog.ThreadsFor(1) == 1);

        // Cues: a long recogniser segment reads as several short subtitles,
        // keeping every word, in order, inside the segment's own time.
        const string speech =
            "Nobody in the tavern could agree on whether the storm would arrive before morning. " +
            "A gray heron stood on the pilings and watched the water rise against the sea wall, " +
            "and down the coast road the bus was late again, and the driver blamed the bridge repairs.";
        var cues = AsrCueRules.Split(10, 26, speech);
        Check("a long segment becomes several cues", cues.Count >= 3, $"{cues.Count}");
        Check("the first cue starts where the segment does", Math.Abs(cues[0].Start - 10) < 1e-6);
        Check("the last cue ends where the segment does", Math.Abs(cues[^1].End - 26) < 1e-6);
        Check("cues never overlap and never go backwards",
            cues.Zip(cues.Skip(1)).All(pair =>
                pair.Second.Start >= pair.First.End - 1e-6 && pair.Second.End >= pair.Second.Start));
        Check("every cue fits two lines of 42 characters",
            cues.All(cue => cue.Text.Split('\n').Length <= 2 &&
                            cue.Text.Split('\n').All(line => line.Length <= AsrCueRules.MaxLineChars)));
        Check("no word is lost or reordered",
            AsrCueRules.Normalize(string.Join(' ', cues.Select(cue => cue.Text.Replace('\n', ' ')))) ==
            AsrCueRules.Normalize(speech));
        Check("no cue is shorter than the flash bound",
            cues.All(cue => cue.End - cue.Start >= AsrCueRules.MinCueSeconds - 1e-6));

        // A film's music cues are not subtitles. The recogniser marks them in
        // brackets, and the live pass wrote 800 of them into a 3,239-cue
        // transcript - which is what put a line on screen over every scene
        // change, between the lines somebody actually spoke.
        Check("a segment that is only an annotation becomes no cue",
            AsrCueRules.Split(0, 3, "(dramatic music)").Count == 0 &&
            AsrCueRules.Split(0, 3, "[MUSIC]").Count == 0 &&
            AsrCueRules.Split(0, 3, "♪ ♪").Count == 0,
            $"{AsrCueRules.Split(0, 3, "(dramatic music)").Count}");
        Check("an annotation inside a line leaves the words",
            AsrCueRules.Speech("(laughs) Run, Kiri!") == "Run, Kiri!" &&
            AsrCueRules.Speech("I told you [sighs] twice.") == "I told you twice.",
            AsrCueRules.Speech("(laughs) Run, Kiri!"));
        Check("the words around an annotation are one cue, not two",
            AsrCueRules.Split(5, 8, "(whispering) Stay here.").Single().Text == "Stay here.");

        // Two cues on screen at once draw both lines and one goes a moment
        // later, which is the other half of what reads as a flicker.
        var sequence = new List<AsrCue>();
        AsrCueRules.Append(sequence, new AsrCue(10, 14, "first"));
        AsrCueRules.Append(sequence, new AsrCue(12, 16, "second"));
        Check("a cue that starts inside the one before it trims it",
            sequence.Count == 2 && Math.Abs(sequence[0].End - 12) < 1e-6 &&
            sequence[1].Text == "second" &&
            sequence.Zip(sequence.Skip(1)).All(pair => pair.First.End <= pair.Second.Start + 1e-6),
            $"{sequence[0].End}");

        // Word-timed cues: a cue starts on its own first word instead of on the
        // segment's window, which is what put a cue seconds before its line.
        var spokenWords = new List<AsrWord>
        {
            new(601.90, 602.20, " The"),
            new(602.20, 602.55, " spirit"),
            new(602.55, 602.90, " of"),
            new(602.90, 603.40, " my"),
            new(603.40, 604.20, " ancestors"),
            new(604.20, 604.60, " is"),
            new(604.60, 605.10, " here.")
        };
        var timed = AsrCueRules.SplitAligned(spokenWords);
        Check("an aligned cue starts on its first word",
            timed.Count > 0 && Math.Abs(timed[0].Start - 601.90) < 1e-6, $"{timed.Count}");
        Check("an aligned cue ends on its last word",
            timed.Count > 0 && Math.Abs(timed[^1].End - 605.10) < 1e-6, $"{timed[^1].End}");
        Check("alignment keeps every word",
            AsrCueRules.Normalize(string.Join(' ', timed.Select(cue => cue.Text.Replace('\n', ' ')))) ==
            "The spirit of my ancestors is here.");
        Check("a segment that is only an annotation makes no aligned cue",
            AsrCueRules.SplitAligned(new[] { new AsrWord(0, 1, " (dramatic music)") }).Count == 0);


        // The regression from the live pass: the greedy cut took the whole line
        // and left "repairs." as a cue of its own. No line, and so no cue, is a
        // single orphan word while the words allow a better break.
        const string bridge =
            "Down the coast road, the bus was late again, and the driver blamed the bridge repairs.";
        int Words(string line) => line.Split(new[] { ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;

        var bridgeCues = AsrCueRules.Split(22.48, 26.08, bridge);
        Check("no cue is a single word", bridgeCues.All(cue => Words(cue.Text) >= 2),
            string.Join(" | ", bridgeCues.Select(cue => cue.Text.Replace('\n', '/'))));
        Check("the repaired cue list still fits two lines of 42",
            bridgeCues.All(cue => cue.Text.Split('\n').Length <= 2 &&
                                  cue.Text.Split('\n').All(line => line.Length <= AsrCueRules.MaxLineChars)));
        Check("the repaired cue list still keeps the flash bound",
            bridgeCues.All(cue => cue.End - cue.Start >= AsrCueRules.MinCueSeconds - 1e-6));
        Check("the repaired split keeps and orders every word",
            AsrCueRules.Normalize(string.Join(' ', bridgeCues.Select(cue => cue.Text.Replace('\n', ' ')))) ==
            AsrCueRules.Normalize(bridge));
        Check("the repairs word now shares a line",
            bridgeCues.Any(cue => cue.Text.Contains("repairs", StringComparison.Ordinal) &&
                                  Words(cue.Text) > 1));

        // The rule is about the words, not this one sentence: the chunker holds it
        // on every sample that has room, and never creates an empty or overlong
        // line to do it.
        var samples = new[]
        {
            bridge,
            "A gray heron stood on the pilings and watched the water rise against the sea wall.",
            "and the driver blamed the bridge repairs",
            "one two three four five six seven eight nine ten eleven twelve thirteen fourteen"
        };
        Check("no chunked cue is a single word across the samples",
            samples.SelectMany(sample => AsrCueRules.Chunk(sample)).All(cue => Words(cue) >= 2),
            string.Join(" | ", samples.SelectMany(sample => AsrCueRules.Chunk(sample))
                .Select(cue => cue.Replace('\n', '/'))));
        Check("no line is empty or over the limit after the repair",
            samples.SelectMany(sample => AsrCueRules.Lines(sample))
                .All(line => line.Length is > 0 && line.Length <= AsrCueRules.MaxLineChars));

        var wrapped = AsrCueRules.Wrap(
            "The harbor lights came on one by one along the eastern pier and the fishermen argued.");
        var lines = wrapped.Split('\n');
        Check("a long line wraps to two", lines.Length == 2, wrapped);
        Check("both wrapped lines stay inside the limit",
            lines.All(line => line.Length <= AsrCueRules.MaxLineChars));

        Check("a whole-second timestamp uses SRT's comma",
            AsrCueRules.Timestamp(3661.234) == "01:01:01,234", AsrCueRules.Timestamp(3661.234));
        Check("a negative timestamp clamps to zero", AsrCueRules.Timestamp(-5) == "00:00:00,000");

        var srt = AsrCueRules.Srt(cues);
        Check("the SRT is numbered from one", srt.StartsWith("1\n00:00:10,000 --> ", StringComparison.Ordinal),
            srt[..Math.Min(40, srt.Length)]);
        Check("the SRT ends on a blank line", srt.EndsWith("\n\n", StringComparison.Ordinal));
        Check("the SRT carries every cue",
            srt.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Length == cues.Count);

        // The engine's own output line.
        Check("a recognition segment is parsed",
            AsrService.TryParseSegment("[00:00:12.340 --> 00:00:15.000]   Hello there.",
                out var start, out var end, out var text) &&
            Math.Abs(start - 12.34) < 1e-6 && Math.Abs(end - 15) < 1e-6 && text == "Hello there.");
        Check("a bare timestamp is not a segment",
            !AsrService.TryParseSegment("[00:00:12.340]", out _, out _, out _));
        Check("an empty segment is not a cue",
            !AsrService.TryParseSegment("[00:00:01.000 --> 00:00:02.000]", out _, out _, out _));

        // Everything downloaded sits in one folder beside the player.
        Check("models land in packages\\asr\\models",
            AsrService.ModelsFolder.EndsWith(
                Path.Combine("packages", "asr", "models"), StringComparison.OrdinalIgnoreCase),
            AsrService.ModelsFolder);
        Check("cues are cached in packages\\asr\\cues",
            AsrService.CueFolder.EndsWith(
                Path.Combine("packages", "asr", "cues"), StringComparison.OrdinalIgnoreCase));

        var probe = Path.Combine(Path.GetTempPath(), "savitar-asr-check.mp4");
        File.WriteAllText(probe, "one");
        var firstCue = AsrService.CueFileFor(probe);
        File.AppendAllText(probe, "two");
        var secondCue = AsrService.CueFileFor(probe);
        File.Delete(probe);
        Check("a cue file is an .srt beside the model folder",
            firstCue.EndsWith(".srt", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(firstCue) == AsrService.CueFolder);
        Check("a rewritten file transcribes under a different key", firstCue != secondCue,
            firstCue + " vs " + secondCue);
        Check("a language gets a cue file of its own",
            AsrService.CueFileFor("film.mkv") != AsrService.CueFileFor("film.mkv", "deu_Latn"));
        Check("a hostile file name becomes a safe stem",
            AsrService.SafeStem("a/b:c*d?e\"f<g>h|i").All(c =>
                Array.IndexOf(Path.GetInvalidFileNameChars(), c) < 0) &&
            AsrService.SafeStem("   ") == "subtitles");

        // Translation: the model's own 202 languages, the codes the recogniser
        // reports, and a cue file that follows the language.
        var languages = TranslationLanguages.All;
        Check("202 languages are offered, the model's whole list", languages.Count == 202,
            $"{languages.Count}");
        Check("every language has a FLORES code and a name",
            languages.All(language => language.Code.Length >= 6 && language.Code.Contains('_') &&
                                      language.Name.Length > 0));
        Check("no language code appears twice",
            languages.Select(language => language.Code).Distinct().Count() == languages.Count);
        Check("the picker is sorted by name",
            languages.SequenceEqual(languages.OrderBy(language => language.Name, StringComparer.Ordinal)));
        Check("English is offered and named",
            TranslationLanguages.IsKnown("eng_Latn") &&
            TranslationLanguages.NameOf("eng_Latn") == "English");
        Check("an unknown code is not offered", !TranslationLanguages.IsKnown("xx_Latn") &&
                                                 TranslationLanguages.NameOf("xx_Latn") == "xx_Latn");

        // English audio with an English target is no translation: the recogniser
        // already wrote those words, and a pass through the model only rewrites
        // them. A file with no subtitles still gets its automatic track.
        Check("English audio with an English target needs no translation",
            TranslationLanguages.IsSameLanguage("en", "eng_Latn") &&
            TranslationLanguages.IsSameLanguage("en", TranslationLanguages.ForPackId("en")));
        Check("another target still translates",
            !TranslationLanguages.IsSameLanguage("en", "spa_Latn") &&
            !TranslationLanguages.IsSameLanguage("es", "eng_Latn"));
        Check("an unknown detected language is never taken as the target",
            !TranslationLanguages.IsSameLanguage(null, "eng_Latn") &&
            !TranslationLanguages.IsSameLanguage("", "eng_Latn"));
        Check("the recogniser's two-letter codes reach a FLORES code",
            TranslationLanguages.FromIso("ja") == "jpn_Jpan" &&
            TranslationLanguages.FromIso("de") == "deu_Latn" &&
            TranslationLanguages.FromIso("zh") == "zho_Hans" &&
            TranslationLanguages.FromIso(null) == TranslationLanguages.DefaultSource);
        Check("every mapped code is a language the model has",
            new[] { "en", "de", "fr", "es", "it", "pt", "ru", "ja", "ko", "zh", "ar", "hi", "tr", "pl" }
                .All(iso => TranslationLanguages.IsKnown(TranslationLanguages.FromIso(iso))));
        // One pack: the model and the translator in a single archive, so the
        // card has one download rather than a menu of them.
        Check("the subtitles pack is pinned by size and SHA-256",
            SubtitlesPackService.PackBytes == 795_316_855L &&
            SubtitlesPackService.PackSha256.Length == 64 &&
            SubtitlesPackService.PackSha256.All(c => Uri.IsHexDigit(c)));
        Check("the pack comes from the player's own release repo",
            SubtitlesPackService.PackUrl.StartsWith("https://", StringComparison.Ordinal) &&
            SubtitlesPackService.PackUrl.Contains("rife-torch-pack/releases/download/") &&
            SubtitlesPackService.PackUrl.EndsWith(SubtitlesPackService.PackFile, StringComparison.Ordinal));
        Check("the pack carries the model and every translator file",
            SubtitlesPackService.PackBytes >
            AsrCatalog.Model.Bytes +
            SubtitlesPackService.TranslationFiles.Sum(file => file.Bytes));
        Check("the pack is one archive, not a folder of them",
            SubtitlesPackService.PackFile.EndsWith(".zip", StringComparison.Ordinal) &&
            SubtitlesPackService.PackFolder.EndsWith(
                Path.Combine("packages", "subtitles"), StringComparison.OrdinalIgnoreCase));
        Check("the translator's files are named with their sizes",
            SubtitlesPackService.TranslationFiles.Any(file => file.Name == "model.bin" && file.Bytes > 0) &&
            SubtitlesPackService.TranslationFiles.All(file => file.Bytes > 0));
        Check("the translation model lands in packages\\translate\\model",
            TranslationService.ModelFolder.EndsWith(
                Path.Combine("packages", "translate", "model"), StringComparison.OrdinalIgnoreCase),
            TranslationService.ModelFolder);
        Check("the translator takes half the physical cores",
            TranslationService.ThreadsFor(16) == 4 && TranslationService.ThreadsFor(4) == 2);

        // The cost line has to say what the feature takes, in the units a user
        // understands: VRAM on the GPU path, cores and RAM without one.
        Check("the GPU cost line names VRAM",
            AsrService.CostLine(AsrCatalog.Model, gpu: true).Contains("VRAM"));
        Check("the CPU cost line names cores",
            AsrService.CostLine(AsrCatalog.Model, gpu: false).Contains("cores"));

        // Ranged downloads: the ranges must cover the file exactly once, or a
        // pack would arrive with holes in it.
        var plan = PackDownload.Plan(1_000_000_000L, PackDownload.Connections);
        Check("a 1 GB download is split six ways", plan.Count == 6, $"{plan.Count}");
        Check("the ranges start at zero and cover the file",
            plan[0].Offset == 0 && plan.Sum(range => range.Count) == 1_000_000_000L);
        Check("the ranges are contiguous and never overlap",
            plan.Zip(plan.Skip(1)).All(pair => pair.Second.Offset == pair.First.Offset + pair.First.Count));
        Check("no range is empty", plan.All(range => range.Count > 0));
        Check("a small file stays on one connection", PackDownload.Plan(1_000_000L, 6).Count == 1);
        Check("a zero-length file has no ranges", PackDownload.Plan(0, 6).Count == 0);
        Check("one connection means one range", PackDownload.Plan(100_000_000L, 1).Count == 1);

        // The card's rate is always MB/s, and a slow line still reads as a number.
        Check("a fast transfer reads in MB/s",
            AsrCatalog.RateLabel(61_100_000) == "58.3 MB/s", AsrCatalog.RateLabel(61_100_000));
        Check("a slow transfer keeps two decimals",
            AsrCatalog.RateLabel(524_288) == "0.50 MB/s", AsrCatalog.RateLabel(524_288));
        Check("no transfer reads as a bare unit",
            AsrCatalog.RateLabel(0).EndsWith(" MB/s", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // Dropped-frame diagnosis
    // ------------------------------------------------------------------

    private static void DropDiagnosisRules()
    {
        Group("Dropped-frame diagnosis");

        static DropSignals Drops(
            double percent = 2.0, int dropped = 60, int presented = 3000,
            double cpu = 20, double gpu3d = 20, double compute = 0,
            double decode = 5, double codec = 5, double memory = 50,
            double fps = 60, FrameGenerationMode mode = FrameGenerationMode.Off,
            int multiple = 1, double scale = 0.7, bool upscaling = false,
            bool hardware = true, string codecName = "HEVC",
            bool stalled = false, double playerCpu = -1, bool deband = false,
            bool subtitles = false, bool transcribing = false,
            bool shared = false, double buffering = -1)
            => new(percent, dropped, presented, cpu, gpu3d, compute, decode, codec,
                   memory, fps, 23.976, multiple, scale, mode, upscaling, hardware,
                   codecName, stalled, playerCpu, deband,
                   subtitles, transcribing, shared, buffering);

        var calm = DropDiagnosis.Diagnose(Drops(percent: 0, dropped: 0));
        Check("no drops read as smooth", calm.Severity == DropSeverity.Smooth);
        Check("smooth says so in two words",
            calm.Headline == "No dropped frames" && calm.Advice == "Playback is smooth",
            calm.Headline + " / " + calm.Advice);
        Check("a tenth of a percent and two frames stays quiet",
            DropDiagnosis.SeverityOf(Drops(percent: 0.1, dropped: 2)) == DropSeverity.Smooth);
        Check("half a percent is a warning",
            DropDiagnosis.SeverityOf(Drops(percent: 0.5, dropped: 10)) == DropSeverity.Warning);
        Check("three percent is critical",
            DropDiagnosis.SeverityOf(Drops(percent: 3.0)) == DropSeverity.Critical);
        Check("the headline carries the rate",
            DropDiagnosis.Diagnose(Drops(percent: 6.0, gpu3d: 96)).Headline == "Dropped frames 6.0%",
            DropDiagnosis.Diagnose(Drops(percent: 6.0, gpu3d: 96)).Headline);
        Check("a small rate keeps two decimals",
            DropDiagnosis.HeadlineOf(Drops(percent: 0.42, dropped: 10), DropSeverity.Warning) ==
            "Dropped frames 0.42%",
            DropDiagnosis.HeadlineOf(Drops(percent: 0.42, dropped: 10), DropSeverity.Warning));

        var fgCritical = DropDiagnosis.Diagnose(
            Drops(mode: FrameGenerationMode.Advanced, multiple: 4, gpu3d: 96, percent: 6));
        Check("a critical loss at 4× halves the rate before switching off",
            fgCritical.Advice.Contains("2×", StringComparison.Ordinal), fgCritical.Advice);

        var fgHeavy = DropDiagnosis.Diagnose(
            Drops(mode: FrameGenerationMode.Advanced, multiple: 2, scale: 0.9, gpu3d: 94, percent: 6));
        Check("a generator already at 2× is asked to render fewer pixels first",
            fgHeavy.Advice.Contains("resolution", StringComparison.OrdinalIgnoreCase), fgHeavy.Advice);

        var fgLast = DropDiagnosis.Diagnose(
            Drops(mode: FrameGenerationMode.Advanced, multiple: 2, scale: 0.5, gpu3d: 94, percent: 6));
        Check("only with rate and resolution both at the floor is the generator switched off",
            fgLast.Advice.Contains("Frame Generation off", StringComparison.Ordinal), fgLast.Advice);
        Check("the generator's own load is the stated reason",
            fgCritical.Reason.Contains("96%", StringComparison.Ordinal), fgCritical.Reason);

        var fgMild = DropDiagnosis.Diagnose(
            Drops(mode: FrameGenerationMode.Advanced, multiple: 4, gpu3d: 92, percent: 0.9, dropped: 12));
        Check("a mild loss at 4× asks for 2× instead of off",
            fgMild.Advice.Contains("2×", StringComparison.Ordinal), fgMild.Advice);

        var upscaling = DropDiagnosis.Diagnose(Drops(gpu3d: 94, upscaling: true));
        Check("upscaling is blamed when it owns the 3D engine",
            upscaling.Advice.Contains("Upscaling off", StringComparison.Ordinal), upscaling.Advice);

        var decoder = DropDiagnosis.Diagnose(
            Drops(codec: 97, gpu3d: 12, mode: FrameGenerationMode.Advanced, multiple: 2));
        Check("a saturated decoder outranks the generator",
            decoder.Advice.Contains("decoder", StringComparison.OrdinalIgnoreCase), decoder.Advice);

        // The lever is throughput, not patience: telling someone to watch a film
        // in slow motion is not a fix (2026-12-01).
        // CPU below the point where "switch to hardware decoding" outranks the
        // decoder itself is what puts the software-decoder advice in front.
        var swDecoder = DropDiagnosis.Diagnose(Drops(codec: 99, hardware: false, cpu: 40));
        Check("a saturated software decoder asks for a lighter copy, not slow motion",
            swDecoder.Advice.Contains("lighter copy", StringComparison.Ordinal) &&
            swDecoder.Advice.Contains("frame rate", StringComparison.Ordinal) &&
            !swDecoder.Advice.Contains("speed", StringComparison.OrdinalIgnoreCase) &&
            swDecoder.Reason.Contains("fewer frames", StringComparison.Ordinal), swDecoder.Advice);

        var cpuBound = DropDiagnosis.Diagnose(Drops(cpu: 96, hardware: false, codec: 4));
        Check("software decoding at full CPU asks for hardware decoding",
            cpuBound.Advice.Contains("hardware decoding", StringComparison.OrdinalIgnoreCase),
            cpuBound.Advice);

        var stalled = DropDiagnosis.Diagnose(
            Drops(percent: 0, dropped: 0, presented: 0, stalled: true,
                  mode: FrameGenerationMode.Advanced, multiple: 4, gpu3d: 30));
        Check("a frozen picture outranks a smooth drop rate",
            stalled.Severity == DropSeverity.Critical &&
            stalled.Headline == "Playback is stalled", stalled.Headline);
        Check("a stalled generator is told to come down or go off",
            stalled.Advice.Contains("Frame Generation", StringComparison.Ordinal), stalled.Advice);

        var stalledDecoder = DropDiagnosis.Diagnose(
            Drops(percent: 0, dropped: 0, presented: 0, stalled: true));
        Check("a stall without a generator asks for the file again",
            stalledDecoder.Advice.Contains("again", StringComparison.Ordinal), stalledDecoder.Advice);

        var debanded = DropDiagnosis.Diagnose(Drops(percent: 3, gpu3d: 95, deband: true));
        Check("debanding is blamed when it fills the 3D engine",
            debanded.Advice.Contains("debanding", StringComparison.OrdinalIgnoreCase), debanded.Advice);

        var bothShaders = DropDiagnosis.Diagnose(
            Drops(percent: 3, gpu3d: 95, deband: true, upscaling: true));
        Check("upscaling is named before debanding on the same engine",
            bothShaders.Advice.Contains("Upscaling", StringComparison.Ordinal), bothShaders.Advice);

        // Measured, not reasoned (bench/subtitle-cost.ps1, 2026-11-25): a 4K ASS
        // cue moved the 3D engine by 0.0-0.1 pp in five runs and the player's own
        // CPU by 1-4 % of one core, so subtitles are a CPU cost and are named
        // only where the CPU advice points (0.60.5).
        var subtitled = DropDiagnosis.Diagnose(Drops(percent: 3, gpu3d: 92, subtitles: true));
        Check("subtitles are not blamed for the 3D engine",
            !subtitled.Advice.Contains("subtitles", StringComparison.OrdinalIgnoreCase), subtitled.Advice);

        var subtitlesOnCpu = DropDiagnosis.Diagnose(
            Drops(percent: 3, cpu: 93, playerCpu: 70, subtitles: true));
        Check("subtitles are named where their cost lands - the CPU",
            subtitlesOnCpu.Advice.Contains("subtitles", StringComparison.OrdinalIgnoreCase) &&
            subtitlesOnCpu.Reason.Contains("CPU", StringComparison.Ordinal),
            subtitlesOnCpu.Advice + " · " + subtitlesOnCpu.Reason);

        var idleSubtitles = DropDiagnosis.Diagnose(Drops(percent: 3, gpu3d: 18, subtitles: true));
        Check("subtitles on an idle engine are not blamed",
            !idleSubtitles.Advice.Contains("subtitles", StringComparison.OrdinalIgnoreCase), idleSubtitles.Advice);

        var transcribing = DropDiagnosis.Diagnose(Drops(percent: 3, compute: 96, transcribing: true));
        Check("a transcription pass on the compute queue is named",
            transcribing.Advice.Contains("automatic subtitles", StringComparison.OrdinalIgnoreCase), transcribing.Advice);

        var softwareDecode = DropDiagnosis.Diagnose(
            Drops(percent: 3, cpu: 55, hardware: false, codec: 3));
        Check("software decoding is named before the CPU reads full",
            softwareDecode.Advice.Contains("hardware decoding", StringComparison.OrdinalIgnoreCase), softwareDecode.Advice);

        var decodeEngine = DropDiagnosis.Diagnose(Drops(percent: 3, decode: 94, codec: 5, gpu3d: 12));
        Check("a saturated hardware decoder is read from the decode engine too",
            decodeEngine.Advice.Contains("decoder", StringComparison.OrdinalIgnoreCase), decodeEngine.Advice);

        // Memory on its own drops no frame, so a machine that simply sits at 91 %
        // must not be nagged on every playback; the level speaks only when a loss
        // has no other explanation, and never over a saturated engine (0.60.5).
        var fullMemory = DropDiagnosis.Diagnose(Drops(percent: 0, dropped: 0, memory: 92));
        Check("high memory with nothing lost is left alone",
            fullMemory.Severity == DropSeverity.Smooth &&
            fullMemory.Advice == "Playback is smooth" &&
            !fullMemory.Advice.Contains("memory", StringComparison.OrdinalIgnoreCase),
            fullMemory.Headline + " / " + fullMemory.Advice);

        var squeezed = DropDiagnosis.Diagnose(
            Drops(percent: 2, dropped: 60, memory: 95, cpu: 30, gpu3d: 20));
        Check("memory earns its place when a loss has no other explanation",
            squeezed.Advice.Contains("memory", StringComparison.OrdinalIgnoreCase) &&
            !squeezed.Reason.Contains("drops no frames by itself", StringComparison.Ordinal),
            squeezed.Advice + " · " + squeezed.Reason);

        var busyGenerator = DropDiagnosis.Diagnose(
            Drops(percent: 4, dropped: 120, memory: 95, mode: FrameGenerationMode.Advanced, gpu3d: 92));
        Check("a saturated engine still outranks memory",
            !busyGenerator.Advice.Contains("memory", StringComparison.OrdinalIgnoreCase),
            busyGenerator.Advice);

        var memoryDrops = DropDiagnosis.Diagnose(Drops(percent: 2, cpu: 30, gpu3d: 20, memory: 93));
        Check("memory is named when nothing else is saturated",
            memoryDrops.Advice.Contains("memory", StringComparison.OrdinalIgnoreCase), memoryDrops.Advice);

        var buffering = DropDiagnosis.Diagnose(Drops(percent: 4, shared: true, buffering: 35));
        Check("a share waiting on the wire is told about the connection",
            buffering.Advice.Contains("connection", StringComparison.OrdinalIgnoreCase), buffering.Advice);

        var bufferedShare = DropDiagnosis.Diagnose(
            Drops(percent: 1.0, shared: true, buffering: 100, cpu: 30, gpu3d: 20));
        Check("a share reading ahead of the network is not blamed on it",
            !bufferedShare.Advice.Contains("connection", StringComparison.OrdinalIgnoreCase), bufferedShare.Advice);

        var stalledShare = DropDiagnosis.Diagnose(
            Drops(percent: 0, dropped: 0, presented: 0, stalled: true, shared: true, buffering: 20));
        Check("a frozen share points at the connection, not at the file",
            stalledShare.Headline == "The stream has stopped" &&
            stalledShare.Advice.Contains("connection", StringComparison.OrdinalIgnoreCase),
            stalledShare.Headline + " / " + stalledShare.Advice);

        // The advice now names the extra that is actually on: audio effects when
        // no subtitle track is up, subtitles when one is (measured CPU cost).
        var playerHog = DropDiagnosis.Diagnose(
            Drops(cpu: 96, hardware: true, playerCpu: 70, codec: 4));
        Check("a player burning the CPU is told which extras to shed",
            playerHog.Advice.Contains("audio effects", StringComparison.OrdinalIgnoreCase), playerHog.Advice);

        var competing = DropDiagnosis.Diagnose(Drops(cpu: 96, hardware: true, codec: 4));
        Check("a busy machine with hardware decoding asks to close other apps",
            competing.Advice.Contains("Close other apps", StringComparison.Ordinal), competing.Advice);

        var nothingSaturated = DropDiagnosis.Diagnose(
            Drops(percent: 2, cpu: 30, gpu3d: 20, memory: 40));
        Check("nothing in the player to blame asks for other GPU work, not a slower film",
            nothingSaturated.Advice.Contains("use the GPU", StringComparison.Ordinal) &&
            !nothingSaturated.Advice.Contains("speed", StringComparison.OrdinalIgnoreCase) &&
            nothingSaturated.Reason.Contains("another app", StringComparison.Ordinal),
            nothingSaturated.Advice + " · " + nothingSaturated.Reason);

        var computeBound = DropDiagnosis.Diagnose(
            Drops(mode: FrameGenerationMode.Advanced, compute: 99, gpu3d: 4, percent: 6));
        Check("the generator's reason names the engine that is carrying it",
            computeBound.Reason.Contains("compute engine", StringComparison.Ordinal), computeBound.Reason);

        Check("an unpause mpv dropped is retried",
            PlaybackResume.NeedsUnpause(wantsToPlay: true, mpvPaused: true));

        Check("an unreadable pause counts as unconfirmed",
            PlaybackResume.NeedsUnpause(wantsToPlay: true, mpvPaused: null));

        Check("a player that already runs is not unpaused again",
            !PlaybackResume.NeedsUnpause(wantsToPlay: true, mpvPaused: false));

        Check("an intentional pause is left alone",
            !PlaybackResume.NeedsUnpause(wantsToPlay: false, mpvPaused: true));

        Check("the unpause retry backs off and stays bounded",
            PlaybackResume.DelayFor(0) == TimeSpan.FromMilliseconds(150) &&
            PlaybackResume.DelayFor(1) > PlaybackResume.DelayFor(0) &&
            PlaybackResume.DelayFor(9) == TimeSpan.FromMilliseconds(2000));

        Check("a generating seek holds playback and resumes it",
            PlaybackResume.HoldAcrossSeek(generating: true, paused: false));

        Check("a seek made while paused does not start the film",
            !PlaybackResume.HoldAcrossSeek(generating: true, paused: true));

        Check("Off needs no hold across a seek",
            !PlaybackResume.HoldAcrossSeek(generating: false, paused: false));

        var expiredWrite = new MpvException("Timed out waiting to send a command to mpv.");
        var startFailure = PlaybackResume.DescribeUnpauseFailure(
            wantsToPlay: true, expiredWrite);
        Check("a failed unpause is logged with its exception and its message",
            startFailure is not null &&
            startFailure.Contains("MpvException", StringComparison.Ordinal) &&
            startFailure.Contains("Timed out waiting to send a command", StringComparison.Ordinal),
            startFailure ?? "null");

        Check("the failure line says the retry is what recovers playback",
            startFailure is not null &&
            startFailure.Contains("retry", StringComparison.OrdinalIgnoreCase),
            startFailure ?? "null");

        Check("a start that asked to stay paused reports no unpause failure",
            PlaybackResume.DescribeUnpauseFailure(wantsToPlay: false, expiredWrite) is null);

        // "Did not answer" is not "did not act on the write": the first is a
        // player the retry loop cannot help, the second is the race it exists
        // for. Treating them alike is what spent 52 s on a frozen picture on
        // the tester's 0.60.78 run (0.60.79).
        Check("a timed-out write is mpv not answering, not a dropped write",
            PlaybackResume.IsUnresponsive(expiredWrite));

        Check("a filter that failed in mpv is not an unresponsive player",
            !PlaybackResume.IsUnresponsive(new MpvException("mpv command failed: error running command")));

        Check("an unreadable pause is tolerated once, then it is unresponsive",
            PlaybackResume.MaxUnreadableReads == 2);

        Check("a restart of a playing film comes back playing",
            PlaybackResume.PlayAfterRestart(appPaused: false, mpvPaused: false, atEnd: false));

        Check("a restart of a paused film stays paused",
            !PlaybackResume.PlayAfterRestart(appPaused: true, mpvPaused: true, atEnd: false));

        Check("a switch made on the last frame plays again instead of sitting paused at 00:00",
            PlaybackResume.PlayAfterRestart(appPaused: true, mpvPaused: true, atEnd: true));

        Check("mpv's pause left over from a lost unpause does not pause the restart",
            PlaybackResume.PlayAfterRestart(appPaused: false, mpvPaused: true, atEnd: false));

        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        static (DateTime At, int Dropped, int Presented) Frame(DateTime at, int dropped, int presented)
            => (at, dropped, presented);

        var still = Enumerable.Range(0, 6)
            .Select(i => Frame(t0.AddSeconds(i), 410, 5000)).ToArray();
        Check("identical frame counts for four seconds are a stall",
            DropWindow.IsStalled(still, t0.AddSeconds(5)));

        var moving = Enumerable.Range(0, 6)
            .Select(i => Frame(t0.AddSeconds(i), 410, 5000 + 120 * i)).ToArray();
        Check("a moving picture is not a stall",
            !DropWindow.IsStalled(moving, t0.AddSeconds(5)));

        var dropping = Enumerable.Range(0, 6)
            .Select(i => Frame(t0.AddSeconds(i), 410 + 30 * i, 5000)).ToArray();
        Check("losing every frame is a drop report, not a stall",
            !DropWindow.IsStalled(dropping, t0.AddSeconds(5)));

        var brief = new[] { Frame(t0, 0, 100), Frame(t0.AddSeconds(1), 0, 100) };
        Check("two seconds of silence is not yet a stall",
            !DropWindow.IsStalled(brief, t0.AddSeconds(1)));

        var ramBound = DropDiagnosis.Diagnose(Drops(memory: 97, cpu: 30, gpu3d: 20));
        Check("full memory is named",
            ramBound.Advice.Contains("memory", StringComparison.OrdinalIgnoreCase), ramBound.Advice);

        var idle = DropDiagnosis.Diagnose(Drops(percent: 1.2, cpu: 25, gpu3d: 15, codec: 10, memory: 40));
        Check("nothing saturated does not blame a feature",
            idle.Reason.Contains("outside the picture pipeline", StringComparison.Ordinal),
            idle.Reason);
        var idleGenerator = DropDiagnosis.Diagnose(
            Drops(percent: 1.2, mode: FrameGenerationMode.SvpFlow, gpu3d: 24, codec: 8));
        Check("a generator that is on but idle is offered rather than accused",
            idleGenerator.Advice.Contains("Frame Generation off", StringComparison.Ordinal),
            idleGenerator.Advice);
        Check("and it is offered as one switch, not a list of settings",
            !idleGenerator.Advice.Contains("Upscaling", StringComparison.Ordinal),
            idleGenerator.Advice);

        // With both picture features on and nothing saturated only the heavier
        // one is named: a user has to be able to try one thing at a time.
        var idleBoth = DropDiagnosis.Diagnose(
            Drops(percent: 1.2, mode: FrameGenerationMode.Advanced, gpu3d: 24, upscaling: true, codec: 8));
        Check("with both on the generator is the one named",
            idleBoth.Advice.Contains("Frame Generation off", StringComparison.Ordinal) &&
            !idleBoth.Advice.Contains("Upscaling", StringComparison.Ordinal),
            idleBoth.Advice);
        var idleUpscaling = DropDiagnosis.Diagnose(
            Drops(percent: 1.2, gpu3d: 24, upscaling: true, codec: 8));
        Check("with the generator off, upscaling is the one named",
            idleUpscaling.Advice.Contains("Upscaling off", StringComparison.Ordinal) &&
            !idleUpscaling.Advice.Contains("Frame Generation", StringComparison.Ordinal),
            idleUpscaling.Advice);

        // --keep-open leaves mpv paused on the last frame, so a film that ran out
        // reached the stopped line in the same state as a click on Pause. The end
        // of a file is its own fact, with the two things anyone wants next (0.60.4).
        var ended = DropDiagnosis.Stopped(atEnd: true);
        Check("a finished file says it ended instead of reading as a pause",
            ended.Headline.Contains("ended", StringComparison.Ordinal) &&
            !ended.Headline.Contains("Paused", StringComparison.Ordinal),
            ended.Headline);
        Check("a finished file offers a replay or the next file",
            ended.Advice.Contains("Replay", StringComparison.Ordinal) &&
            ended.Advice.Contains("next", StringComparison.Ordinal),
            ended.Advice);

        var stopped = DropDiagnosis.Stopped(atEnd: false);
        Check("a pause the viewer made still reads as a pause",
            stopped.Headline == "Paused" && stopped.Advice == "Playback is stopped",
            stopped.Headline + " · " + stopped.Advice);
    }

    // ------------------------------------------------------------------
    // Helper processes
    // ------------------------------------------------------------------

    /// <summary>
    /// The player runs ffmpeg, the speech engine and a throwaway mpv as
    /// separate programs. Disposing a Process only releases the handle, so a
    /// helper that is still running when its caller stops waiting has to be
    /// killed - which is what every one of those callers now does through
    /// <see cref="HelperProcess.Terminate"/>.
    /// </summary>
    private static void HelperProcessRules()
    {
        Group("Helper processes");

        var nothingThrew = false;
        try { HelperProcess.Terminate(null); } catch { nothingThrew = true; }
        Check("no helper to stop is not a failure", !nothingThrew);

        using var slow = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 60 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Check("the stand-in helper is running", slow is { HasExited: false });

        var ended = false;
        if (slow is not null)
        {
            HelperProcess.Terminate(slow);
            ended = slow.WaitForExit(3000);
        }
        Check("a helper still running when the job ends is stopped", ended);
        Check("the stopped helper did not reach its own exit",
            slow is null || (slow.HasExited && slow.ExitCode != 0),
            slow is null ? "no process" : "exit " + slow.ExitCode);

        using var finished = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c exit 0",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        finished?.WaitForExit(5000);
        var finishedThrew = false;
        try { HelperProcess.Terminate(finished); } catch { finishedThrew = true; }
        Check("a helper that already exited is left alone",
            !finishedThrew && finished is { HasExited: true, ExitCode: 0 },
            finished is null ? "no process" : "exit " + finished.ExitCode);

        // The job object covers the endings that run no managed code at all - a
        // crash, or TerminateProcess from Task Manager. Kill-on-job-close is the
        // kernel's own behaviour and cannot be observed from inside the process
        // that owns the job, so what is checkable here is membership, which is
        // also what proves the P/Invoke shape (0.60.6).
        using var member = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 30 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Check("a started helper can join the job", member is not null && HelperJob.Attach(member));
        Check("the helper is in the job, so the kernel can take it with the player",
            HelperJob.IsInJob(member));
        HelperProcess.Terminate(member);
        Check("a helper in the job still stops on request",
            member is null || member.WaitForExit(3000));
    }

    /// <summary>
    /// The translator's worker is shut down while a translate may still be in
    /// flight. The gate has to refuse new work first and dispose only once the
    /// call inside has left - disposing it early turned that call's own
    /// <c>Release</c> into an ObjectDisposedException on the shutdown path
    /// (0.60.6, <see cref="TranslationSession.Dispose"/>).
    /// </summary>
    private static void TranslatorShutdownRules()
    {
        Group("Translator shutdown");

        var gate = new WorkerGate();
        using var entered = new ManualResetEventSlim();
        var release = new TaskCompletionSource();
        var inFlight = gate.RunAsync(async _ =>
        {
            entered.Set();
            await release.Task;
            return 1;
        });
        entered.Wait(2000);

        Check("shutdown refuses new translate calls at once",
            gate.BeginClose() && !gate.BeginClose());
        Check("shutdown waits for the call that is inside",
            !gate.WaitQuiet(TimeSpan.FromMilliseconds(150)));

        release.SetResult();
        var translated = 0;
        var threw = false;
        try
        {
            translated = inFlight.GetAwaiter().GetResult();
        }
        catch
        {
            threw = true;
        }

        Check("the in-flight call finishes without its release throwing",
            !threw && translated == 1);
        Check("the gate is quiet once that call has left",
            gate.WaitQuiet(TimeSpan.FromSeconds(5)));

        var refused = false;
        try
        {
            gate.RunAsync(_ => Task.FromResult(2)).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException)
        {
            refused = true;
        }

        Check("a closed gate never sends work to a stopped worker", refused);
    }

    /// <summary>
    /// The pointer disappears over a film after two still seconds - and never
    /// over chrome, never without a film open, never while another app has focus
    /// (0.60.10, <see cref="CursorAutoHide"/>).
    /// </summary>
    private static void CursorRules()
    {
        Group("Pointer over the picture");

        var two = CursorAutoHide.StillFor;
        Check("two still seconds over the picture hides the pointer",
            CursorAutoHide.ShouldHide(two, pointerOverPicture: true, hasMedia: true, windowActive: true));
        Check("a pointer that is still short of two seconds stays",
            !CursorAutoHide.ShouldHide(two - TimeSpan.FromMilliseconds(1),
                pointerOverPicture: true, hasMedia: true, windowActive: true));
        Check("a pointer over the chrome is never hidden",
            !CursorAutoHide.ShouldHide(TimeSpan.FromMinutes(5),
                pointerOverPicture: false, hasMedia: true, windowActive: true));
        Check("nothing is hidden while another app has focus",
            !CursorAutoHide.ShouldHide(TimeSpan.FromMinutes(5),
                pointerOverPicture: true, hasMedia: true, windowActive: false));
        Check("nothing is hidden with no film open",
            !CursorAutoHide.ShouldHide(TimeSpan.FromMinutes(5),
                pointerOverPicture: true, hasMedia: false, windowActive: true));

        Group("The display counter");

        Check("a shown pointer agrees with a counter of zero",
            CursorAutoHide.CounterAgrees(hide: false, counter: 0));
        Check("a showed pointer with a negative counter is not restored yet",
            !CursorAutoHide.CounterAgrees(hide: false, counter: -1));
        Check("a hidden pointer agrees only below zero",
            CursorAutoHide.CounterAgrees(hide: true, counter: -1)
            && !CursorAutoHide.CounterAgrees(hide: true, counter: 0));
        Check("the counter walk is bounded",
            CursorAutoHide.MaxCounterCalls >= 2 && CursorAutoHide.MaxCounterCalls <= 64);
    }

    // ------------------------------------------------------------------
    // First-launch tour
    // ------------------------------------------------------------------

    private static void TourRules()
    {
        Group("First-launch tour");

        var steps = TourScript.Steps;
        // The guide grew to 20 stops in 0.60.68, one per audio card as well as the
        // video ones: the range is there to catch a stop lost in an edit, not to cap
        // what the sidebar holds.
        Check("the tour has a stop for each feature and for the sidebar's cards",
            steps.Count is >= 13 and <= 22, steps.Count.ToString());
        Check("it opens with the greeting",
            steps[0].Narration.StartsWith("Welcome to Savitar Player", StringComparison.Ordinal));
        Check("every stop has a title, a note and a spoken line",
            steps.All(step => step.Title.Length > 0 && step.Note.Length > 0 && step.Narration.Length > 0));
        Check("the stop keys are unique",
            steps.Select(step => step.Key).Distinct().Count() == steps.Count);
        // The line the voice says is also the caption, so the guide reads the same
        // with the sound off (0.60.52).
        Check("the caption shows the spoken line, not a summary of it",
            steps.All(step => step.Narration.Length > 20));
        Check("Trim mode has a stop of its own", steps.Any(step => step.Key == "trim"));
        Check("the sidebar has a stop for every card it opens",
            new[] { "enhancement", "frame-generation", "hdr", "deband", "low-power", "audio-sync", "level", "output", "night-mode", "dialogue", "spatializer" }
                .All(key => steps.Any(step => step.Key == key)));
        Check("every stop names its own recorded clip",
            steps.Select(step => step.Clip).Distinct().Count() == steps.Count);
        Check("the clips are numbered in the order they are shown",
            steps.Select((step, index) => step.Clip.StartsWith((index + 1).ToString("00") + "-", StringComparison.Ordinal))
                .All(numbered => numbered));
        Check("every clip ships beside the app",
            steps.All(step => File.Exists(TourScript.ClipPath(step))),
            TourScript.ClipPath(steps[0]));
        Check("no spoken line runs past 26 words",
            steps.Max(step => TourScript.Words(step.Narration)) <= 26);
        Check("the whole guide reads in 55-90 seconds",
            TourScript.Seconds is >= TourScript.MinSeconds and <= TourScript.MaxSeconds,
            $"{TourScript.Seconds:0.0} s over {TourScript.WordCount} words");
        Check("the silent fallback holds every stop for at least a second",
            steps.All(step => TourScript.ReadSeconds(step) >= 1.5));
        // The beats are design, not slack: a stop holds for a moment on top of its
        // words so the ring can be looked at. The bound therefore follows the stop
        // count (the guide grew to 20 stops in 0.60.68) instead of the flat 95 s
        // written for a 16-stop one, and the words themselves still have to fit
        // MaxSeconds above.
        Check("the silent fallback still fits the guide's budget",
            steps.Sum(step => TourScript.ReadSeconds(step)) <= 55 + steps.Count * 2.5);

        // The offer is the TourSeen flag, not "no settings file existed at load":
        // the reset writes a fresh settings file straight away, so that test was
        // false on every launch after one and the guide never appeared (0.60.50).
        var fresh = new AppSettings();
        Check("a fresh or reset install has not seen the tour", !fresh.TourSeen);
    }

    // ------------------------------------------------------------------

    // Licence

    // ------------------------------------------------------------------



    /// <summary>

    /// The paid licence: a signed payload the player checks with a public key

    /// compiled in. These checks sign with a throwaway pair, because the real

    /// private key is not in this repository and never will be - which is also

    /// what makes the last two checks meaningful.

    /// </summary>

    private static void LicenceRules()

    {

        Group("Licence");



        using var seller = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var sellerKey = Base64Url(seller.ExportSubjectPublicKeyInfo());



        string Sign(string payloadJson)

        {

            var payload = Encoding.UTF8.GetBytes(payloadJson);

            var signature = seller.SignData(payload, HashAlgorithmName.SHA256,

                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

            return "SVTR1." + Base64Url(payload) + "." + Base64Url(signature);

        }



        var key = Sign("{\"v\":1,\"p\":\"savitar-player\",\"l\":\"LIC-2026-0001\","

            + "\"i\":\"2026-12-01\",\"f\":[\"export\"]}");

        var licence = Entitlement.Verify(key, sellerKey);

        Check("a signed key is accepted", licence is not null);

        Check("it names the licence it was issued for", licence?.Id == "LIC-2026-0001", licence?.Id);

        Check("it unlocks export",

            licence is not null && licence.Features.Contains(LicenceFeature.Export));

        Check("an export key does not unlock the library",

            licence is not null && !licence.Features.Contains(LicenceFeature.Library));



        var both = Entitlement.Verify(Sign(

            "{\"v\":1,\"p\":\"savitar-player\",\"l\":\"LIC-2\",\"i\":\"2026-12-01\","

            + "\"f\":[\"export\",\"library\"]}"), sellerKey);

        Check("a key can carry more than one feature", both is not null && both.Features.Count == 2);



        // The bytes are what was signed, so a payload swapped under a real

        // signature fails even though the signature itself is genuine.

        var signaturePart = key.Split('.')[2];

        var swapped = "SVTR1." + Base64Url(Encoding.UTF8.GetBytes(

            "{\"v\":1,\"p\":\"savitar-player\",\"l\":\"LIC-2026-0001\",\"i\":\"2026-12-01\","

            + "\"f\":[\"export\",\"library\"]}")) + "." + signaturePart;

        Check("a payload swapped under a real signature is refused",

            Entitlement.Verify(swapped, sellerKey) is null);



        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        Check("a key signed by another pair is refused",

            Entitlement.Verify(key, Base64Url(other.ExportSubjectPublicKeyInfo())) is null);

        Check("a key for another product is refused",

            Entitlement.Verify(Sign(

                "{\"v\":1,\"p\":\"other-app\",\"l\":\"LIC-3\",\"i\":\"2026-12-01\",\"f\":[\"export\"]}"),

                sellerKey) is null);

        Check("a key naming no feature this build knows is refused",

            Entitlement.Verify(Sign(

                "{\"v\":1,\"p\":\"savitar-player\",\"l\":\"LIC-4\",\"i\":\"2026-12-01\",\"f\":[\"gift\"]}"),

                sellerKey) is null);

        Check("a key pasted with the line breaks an email added is still read",
            Entitlement.Verify("  " + key[..20] + "\n" + key[20..] + "\r\n", sellerKey) is not null);

        Check("an invoice number is not a key", Entitlement.Verify("INV-2026-0001", sellerKey) is null);



        var shipped = false;

        try

        {

            using var compiled = ECDsa.Create();

            compiled.ImportSubjectPublicKeyInfo(FromBase64Url(Entitlement.PublicKeyBase64), out _);

            shipped = compiled.KeySize == 256;

        }

        catch (CryptographicException)

        {

        }



        Check("the public key compiled into the build is a P-256 key", shipped);

        // The unlock card verifies the pasted key itself and hands that result
        // over; Accept must remember it without a second check, and an empty
        // key read afterwards must clear it.
        var granted = Entitlement.Verify(key, sellerKey);
        if (granted is not null)
            Entitlement.Accept(granted);
        Check("a licence already verified is remembered as it was handed over",
            granted is not null && Entitlement.IsUnlocked(LicenceFeature.Export));

        Entitlement.Load("");
        Check("reading an empty key clears it again", !Entitlement.IsUnlocked(LicenceFeature.Export));

        Check("no key means nothing is unlocked", !Entitlement.IsUnlocked(LicenceFeature.Export));

        Check("a key signed by any other pair does not unlock the player",

            !Entitlement.Load(key) && !Entitlement.IsUnlocked(LicenceFeature.Export));

    }



    private static string Base64Url(byte[] bytes) =>

        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');



    private static byte[] FromBase64Url(string text)

    {

        var padded = text.Replace('-', '+').Replace('_', '/');

        padded += new string('=', (4 - padded.Length % 4) % 4);

        return Convert.FromBase64String(padded);

    }



    // ------------------------------------------------------------------

    // Runner

    // ------------------------------------------------------------------

    /// <summary>Perceived brightness, 0-1, so a contrast check reads as one
    /// comparison instead of three channel tests.</summary>
    private static double Luminance(string hex)
    {
        if (!ThemePalette.TryArgb(hex, out var argb))
            return 0;
        return (0.2126 * ((argb >> 16) & 0xFF) + 0.7152 * ((argb >> 8) & 0xFF) + 0.0722 * (argb & 0xFF)) / 255.0;
    }

    // ------------------------------------------------------------------
    // Community links
    // ------------------------------------------------------------------

    /// <summary>
    /// The two title-bar addresses and the block the report button copies. A dead
    /// link is the failure this guards: the invite is printed on the download page,
    /// so an address changed in one place and not the other has to fail here.
    /// </summary>
    // ------------------------------------------------------------------
    // Log privacy
    // ------------------------------------------------------------------

    /// <summary>
    /// What the log may keep. A playback log is a viewing history, so the checks
    /// are written against the lines that actually appear in one - an open, a
    /// waveform pass, a share address, a download failure - and not against
    /// invented strings.
    /// </summary>
    private static void LogSafeRules()
    {
        Group("Log privacy");

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var machine = Environment.MachineName;

        var opened = LogSafe.Text(@"open requested: D:\Downloads\A Working Man 2019 2160p.mkv");
        Check("a media path loses its folder and its name",
            opened == @"open requested: D:\…\<file>.mkv", opened);

        // The player normalises a path it was handed to forward slashes; the first
        // cut of this rule only knew backslashes and let the title through.
        var slashed = LogSafe.Text("open requested: D:/Downloads/2020 LG OLED  The Black 4K HDR 60fps.mp4");
        Check("a forward-slash path is masked as well as a backslash one",
            slashed == @"open requested: D:/…\<file>.mp4", slashed);

        var photo = LogSafe.Text(@"open photo: C:\Users\someone\Pictures\holiday.jpg");
        Check("a still loses its name too", !photo.Contains("holiday"), photo);

        var bare = LogSafe.Text("waveform pass: with_motion_blur.mp4 - samples=406016 exit=0");
        Check("a bare file name is masked and the rest of the line survives",
            bare == "waveform pass: <file>.mp4 - samples=406016 exit=0", bare);

        var share = LogSafe.Text(@"share host: http://192.168.1.5:8765 file=D:\x.mkv");
        Check("a share address keeps its shape and loses the host",
            share == @"share host: http://<address>:8765 file=D:\…\<file>.mkv", share);

        var thrown = LogSafe.Text(
            @"export failed - System.UnauthorizedAccessException: Access to the path 'C:\Users\someone\Videos\out.mp4' is denied.");
        Check("an exception message is masked, not dropped",
            thrown.Contains("UnauthorizedAccessException") && !thrown.Contains("someone") && !thrown.Contains("out.mp4"),
            thrown);

        var named = LogSafe.Text($@"gpu probe: running on {machine} for {profile}\Documents");
        Check("the machine name and the profile path are not written",
            !named.Contains(machine) && !named.Contains(profile), named);

        Check("the separator after the profile survives",
            named.Contains("%USERPROFILE%\\Documents"), named);

        var unc = LogSafe.Text(@"open requested: \\nas\media\Films\Alien.mkv");
        Check("a UNC share loses the server and the file",
            unc == @"open requested: \\…\<file>.mkv", unc);

        const string hash = "3B800BA00068DD64CB371D4CAE3809DC57F2A4AC6EFFA92F219FFFE3ADF3250D";
        Check("a sha256 survives - it identifies a download, not a person",
            LogSafe.Text("pack: matched " + hash).Contains(hash));

        // A crash report's name is 34 mixed characters, so the token rule took it and
        // the one log line that says where the report went read `dumps\<token>.txt`.
        var crashLine = LogSafe.Text(
            @"mpv exited unexpectedly (0xFFFFFFFF) · report C:\Users\someone\AppData\Local\SavitarPlayer\dumps\crash-20261130-021518-0xFFFFFFFF.txt");
        Check("the crash report's own name survives the token rule",
            crashLine.Contains("crash-20261130-021518-0xFFFFFFFF.txt") && !crashLine.Contains("<token>"),
            crashLine);

        const string key = "sk-live-9fJ2kLm4Qp7Rt1Vw3Xy6Za8Bc";
        Check("a key of the same shape is still masked",
            !LogSafe.Text("upload key " + key).Contains(key),
            LogSafe.Text("upload key " + key));

        // mpv's own voice, verbatim: this is the shape a crash report's output section
        // holds, and it is the sentence that used to reach a dump file untouched.
        var mpvLine = LogSafe.Text(@"Failed to open D:\Downloads\Secret Holiday 2024.mkv.");
        Check("an mpv output line loses the media path and keeps its wording",
            mpvLine == @"Failed to open D:\…\<file>.mkv.", mpvLine);

        var once = LogSafe.Text(@"open requested: D:\Downloads\A Working Man 2019 2160p.mkv");
        Check("the filter is idempotent", LogSafe.Text(once) == once, LogSafe.Text(once));
    }

    // ------------------------------------------------------------------
    // Report payload
    // ------------------------------------------------------------------

    /// <summary>
    /// What the report button posts. The Worker rejects a report without a
    /// description and a version, so the two checks that matter most are that those
    /// are always present and that an unticked log is absent rather than empty-and-
    /// sent anyway.
    /// </summary>
    private static void ReportRules()
    {
        Group("Report payload");

        Check("the inbox address is an https endpoint",
            Uri.TryCreate(ReportSink.DefaultEndpoint, UriKind.Absolute, out var endpoint) &&
            endpoint.Scheme == Uri.UriSchemeHttps && endpoint.AbsolutePath.EndsWith("/api/report", StringComparison.Ordinal),
            ReportSink.DefaultEndpoint);

        Check("the build names a three-part version",
            System.Text.RegularExpressions.Regex.IsMatch(ReportSink.Version, @"^\d+\.\d+\.\d+"),
            ReportSink.Version);

        // The report says about the GPU exactly what the diagnostics file beside it
        // says, and it used to say less: a model and a kind, with the vendor and the
        // driver build left to the attachment. A frame-time report is read against
        // the driver it ran on, so the field carries both.
        var synthetic = new VulkanDeviceInfo(
            Index: 0,
            Name: "AMD Radeon RX 7900 XTX",
            DeviceType: 2,
            DeviceLocalBytes: 24UL * 1024 * 1024 * 1024,
            ComputeQueues: 1,
            ApiVersion: (1u << 22) | (3u << 12),
            VendorId: 0x1002,
            DriverVersion: (2u << 22) | 416u,
            DriverName: "amdvlk64.dll");
        var gpuField = ReportSink.GpuText(synthetic);
        Check("the gpu field names the vendor and the kind",
            gpuField == "AMD Radeon RX 7900 XTX · AMD · discrete · driverVersion 2.0.416 · amdvlk64.dll",
            gpuField);
        Check("an unprobed machine still says so",
            ReportSink.GpuText(null) == "none reported", ReportSink.GpuText(null));

        var minimal = ReportSink.Payload("  the picture stutters on seeking  ", "0.60.84", false,
            ReportSink.Platform, ReportSink.Gpu(), "{}", string.Empty, string.Empty, null);

        using (var parsed = System.Text.Json.JsonDocument.Parse(minimal))
        {
            var root = parsed.RootElement;
            Check("the description is trimmed and the version carried",
                root.GetProperty("description").GetString() == "the picture stutters on seeking" &&
                root.GetProperty("version").GetString() == "0.60.84",
                root.GetProperty("description").GetString());
            Check("a release is labelled a release",
                root.GetProperty("stage").GetString() == "release", root.GetProperty("stage").GetString());
            Check("no screenshot key when the picture is not attached",
                !root.TryGetProperty("screenshot", out _));
            Check("the log and diagnostics keys exist even when empty",
                root.TryGetProperty("log", out _) && root.TryGetProperty("diagnostics", out _));
        }

        // A real report read back from the inbox had a clean log and still carried
        // D:\Downloads in its settings block: the folder and the recent list are a
        // viewing history in path form, and the key is a secret.
        var settingsJson = ReportSink.SettingsJson(new AppSettings
        {
            LastFolder = @"D:\Downloads",
            RecentFiles = new List<string> { @"D:\Downloads\A Film.mkv" },
            ExportKey = "LIC-2026-0001",
        });
        Check("the settings block drops the last folder, the recent files and the key",
            !settingsJson.Contains("LastFolder") && !settingsJson.Contains("RecentFiles") &&
            !settingsJson.Contains("ExportKey") && !settingsJson.Contains("Downloads"),
            settingsJson.Length.ToString());
        Check("the settings block still carries a preference worth reading",
            settingsJson.Contains("Volume"), settingsJson);

        var quoted = ReportSink.Payload("it said \"unknown error\" and stopped", "0.60.84", true,
            ReportSink.Platform, ReportSink.Gpu(), @"{""LastFolder"": ""D:\\Downloads\\A Film.mkv""}",
            "00:00:01 open requested: D:/…/<file>.mp4", "version: x", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });

        using (var parsed = System.Text.Json.JsonDocument.Parse(quoted))
        {
            var root = parsed.RootElement;
            Check("a description with quotes round-trips",
                root.GetProperty("description").GetString() == "it said \"unknown error\" and stopped");
            Check("a dev run says so",
                root.GetProperty("stage").GetString() == "dev build", root.GetProperty("stage").GetString());
            Check("a settings path cannot carry a file name into the report",
                !root.GetProperty("settings").GetString()!.Contains("A Film"),
                root.GetProperty("settings").GetString());
            Check("the screenshot goes in as base64",
                root.TryGetProperty("screenshot", out var shot) && shot.GetString() == "/9j/4A==");
        }
    }

    private static void CommunityRules()
    {
        Group("Community links");

        Check("the community invite is an absolute https address",
            Uri.TryCreate(CommunityLinks.ServerUrl, UriKind.Absolute, out var server) &&
            server.Scheme == Uri.UriSchemeHttps && server.Host.Length > 0,
            CommunityLinks.ServerUrl);

        Check("the invite is a code, not a channel link",
            Uri.TryCreate(CommunityLinks.ServerUrl, UriKind.Absolute, out var invite) &&
            !invite.AbsolutePath.Contains("/channels/", StringComparison.OrdinalIgnoreCase),
            CommunityLinks.ServerUrl);

        Check("the support link opens a channel inside the guild the invite joins",
            CommunityLinks.SupportUrl.Contains(CommunityLinks.GuildId, StringComparison.Ordinal) &&
            CommunityLinks.SupportUrl.Contains(CommunityLinks.SupportChannelId, StringComparison.Ordinal),
            CommunityLinks.SupportUrl);

        var report = CommunityLinks.Report(dev: false, logLines: 5);
        Check("the report block names the build and the platform",
            report.Contains("Savitar Player ", StringComparison.Ordinal) &&
            report.Contains("Windows ", StringComparison.Ordinal),
            report.Split('\n')[0]);

        Check("the report block points at the log, the diagnostics and the dumps",
            report.Contains("log: ", StringComparison.Ordinal) &&
            report.Contains("diagnostics: ", StringComparison.Ordinal) &&
            report.Contains("dumps: ", StringComparison.Ordinal));
    }

    private static void Group(string name) => Console.WriteLine("\n" + name);

    private static void Check(string what, bool condition, string? detail = null)
    {
        _checks++;
        if (condition)
        {
            Console.WriteLine("PASS " + what);
            return;
        }

        _failures++;
        Console.WriteLine("FAIL " + what + (detail is null ? "" : " · " + detail));
    }

    private static void Near(string what, double actual, double expected, double tolerance)
    {
        Check(what, Math.Abs(actual - expected) <= tolerance,
            $"actual {actual:0.######} expected {expected:0.######}");
    }
}
