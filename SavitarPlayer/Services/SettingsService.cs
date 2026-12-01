using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SavitarPlayer.Services.Share;

namespace SavitarPlayer.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new SmoothMotionConverter(),
            new RatePresetConverter(),
            new ExportCodecConverter(),
            new HdrModeConverter(),
            new HdrDisplayProfileConverter(),
            new JsonStringEnumConverter()
        }
    };

    /// <summary>
    /// Reads the Smooth Motion mode tolerantly. "Standard" and "Algorithmic"
    /// were removed from the app, and a settings file that still names one would
    /// otherwise fail to deserialize - which the catch in <see cref="Load"/> turns
    /// into a full reset of every unrelated setting. An old name maps to
    /// Advanced, the generating mode that replaces them.
    /// </summary>
    private sealed class SmoothMotionConverter : JsonConverter<FrameGenerationMode>
    {
        public override FrameGenerationMode Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString()?.Trim().ToLowerInvariant() switch
                {
                    "advanced" => FrameGenerationMode.Advanced,
                    "svpflow" => FrameGenerationMode.SvpFlow,
                    "standard" or "algorithmic" => FrameGenerationMode.Advanced,
                    _ => FrameGenerationMode.Off
                };
            }

            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
                return Enum.IsDefined(typeof(FrameGenerationMode), number)
                    ? (FrameGenerationMode)number
                    : FrameGenerationMode.Off;

            reader.Skip();
            return FrameGenerationMode.Off;
        }

        public override void Write(
            Utf8JsonWriter writer,
            FrameGenerationMode value,
            JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }

    /// <summary>
    /// Reads the rate preset tolerantly. It replaced the old refresh-divisor
    /// setting, and a hand-edited or stale name would otherwise throw inside
    /// deserialization - which <see cref="Load"/> turns into a reset of every
    /// unrelated setting. Anything unknown falls back to 2×, the safe baseline.
    /// </summary>
    private sealed class RatePresetConverter : JsonConverter<FrameRatePreset>
    {
        public override FrameRatePreset Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString()?.Trim().ToLowerInvariant() switch
                {
                    "double" or "2x" or "2×" => FrameRatePreset.Double,
                    "triple" or "3x" or "3×" => FrameRatePreset.Triple,
                    "quadruple" or "4x" or "4×" => FrameRatePreset.Quadruple,
                    "matchhz" or "match hz" or "matchdisplayhz" => FrameRatePreset.MatchHz,
                    _ => FrameRatePreset.Double
                };
            }

            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
                return Enum.IsDefined(typeof(FrameRatePreset), number)
                    ? (FrameRatePreset)number
                    : FrameRatePreset.Double;

            reader.Skip();
            return FrameRatePreset.Double;
        }

        public override void Write(
            Utf8JsonWriter writer,
            FrameRatePreset value,
            JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }

    /// <summary>
    /// Reads the export codec tolerantly for the same reason as the others: a
    /// name this build does not know must not abort deserialization and reset
    /// every unrelated setting. Anything unrecognised falls back to H.264,
    /// which every ffmpeg build can produce.
    /// </summary>
    private sealed class ExportCodecConverter : JsonConverter<ExportCodec>
    {
        public override ExportCodec Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString()?.Trim().ToLowerInvariant() switch
                {
                    "hevc10" or "hevc" or "h265" or "hevc_10" => ExportCodec.Hevc10,
                    "av1_10" or "av1" or "av1ten" => ExportCodec.Av1_10,
                    _ => ExportCodec.H264
                };
            }

            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
                return Enum.IsDefined(typeof(ExportCodec), number)
                    ? (ExportCodec)number
                    : ExportCodec.H264;

            reader.Skip();
            return ExportCodec.H264;
        }

        public override void Write(
            Utf8JsonWriter writer,
            ExportCodec value,
            JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }

    /// <summary>
    /// Reads the HDR mode tolerantly. The five old names (Auto, Dynamic,
    /// Static, Passthrough, Off) all have to load into the two-entry enum:
    /// Static was a second Dynamic, Passthrough and Off are now the one
    /// untouched path. <see cref="ReadHdrMode"/> re-reads the raw JSON with the
    /// file's schema version and does the authoritative mapping; this converter
    /// only stops an unknown name from aborting the whole settings load.
    /// </summary>
    private sealed class HdrModeConverter : JsonConverter<HdrMode>
    {
        public override HdrMode Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString()?.Trim().ToLowerInvariant() switch
                {
                    "off" or "passthrough" => HdrMode.Off,
                    _ => HdrMode.Dynamic
                };
            }

            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
            {
                // 3/4 were Passthrough/Off in the old ordering. A v1 file with
                // 0, 1 or 2 is Auto/Dynamic/Static, all of which become Dynamic.
                return number is 3 or 4 ? HdrMode.Off : HdrMode.Dynamic;
            }

            reader.Skip();
            return HdrMode.Dynamic;
        }

        public override void Write(
            Utf8JsonWriter writer,
            HdrMode value,
            JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }

    /// <summary>
    /// Reads the display capability selection tolerantly for the same reason as
    /// the other custom converters: a stale or hand-edited name must not reset
    /// every unrelated setting. Anything unknown falls back to Auto, which
    /// re-detects the panel.
    /// </summary>
    private sealed class HdrDisplayProfileConverter : JsonConverter<HdrDisplayProfile>
    {
        public override HdrDisplayProfile Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString()?.Trim().ToLowerInvariant() switch
                {
                    "displayhdr400" or "hdr400" or "400" => HdrDisplayProfile.DisplayHdr400,
                    "displayhdr400trueblack" or "hdr400trueblack" or "400trueblack"
                        => HdrDisplayProfile.DisplayHdr400TrueBlack,
                    "displayhdr500" or "hdr500" or "500" => HdrDisplayProfile.DisplayHdr500,
                    "displayhdr600" or "hdr600" or "600" => HdrDisplayProfile.DisplayHdr600,
                    "displayhdr1000" or "hdr1000" or "1000" => HdrDisplayProfile.DisplayHdr1000,
                    "displayhdr1400" or "hdr1400" or "1400" => HdrDisplayProfile.DisplayHdr1400,
                    "oled" => HdrDisplayProfile.Oled,
                    "manual" => HdrDisplayProfile.Manual,
                    _ => HdrDisplayProfile.Auto
                };
            }

            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
                return Enum.IsDefined(typeof(HdrDisplayProfile), number)
                    ? (HdrDisplayProfile)number
                    : HdrDisplayProfile.Auto;

            reader.Skip();
            return HdrDisplayProfile.Auto;
        }

        public override void Write(
            Utf8JsonWriter writer,
            HdrDisplayProfile value,
            JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }

    public SettingsService()
    {
        var directory = AppPaths.Folder;
        Directory.CreateDirectory(directory);
        SettingsPath = Path.Combine(directory, "settings.json");
    }

    public string SettingsPath { get; }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return new AppSettings();

            var json = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            // Read before it is overwritten: a file below 3 predates a black of 0
            // meaning infinite contrast rather than "unset".
            var storedVersion = settings.SettingsVersion;
            settings.Volume = Math.Clamp(settings.Volume, 0, 150);
            settings.FsrSharpness = Math.Clamp(settings.FsrSharpness, 0, 100);
            var (smoothMotion, migratedSmoothMotion) = ReadSmoothMotion(json, settings);
            settings.SmoothMotion = smoothMotion;
            var (hdrMode, migratedHdrMode) = ReadHdrMode(json, settings);
            settings.HdrMode = hdrMode;
            settings.HdrDisplayPeakNits = Math.Clamp(settings.HdrDisplayPeakNits, 0,
                (int)DisplayHdrService.MaxPeakNits);
            var migratedDisplay = MigrateDisplayCapability(settings, storedVersion);
            settings.SettingsVersion = 3;
            settings.PlaybackSpeed = Math.Clamp(Math.Round(settings.PlaybackSpeed * 4) / 4, 0.25, 4.0);
            // A file written before the share buffer existed deserialises as 0;
            // keep the shipped default instead of clamping it to the floor, and a
            // buffer from a version that offered more choices (0.10, 0.25) lands
            // on the nearest one the box still lists, so the delay it quotes and
            // the entry it shows are the same number.
            settings.ShareBufferSeconds = ShareRules.SnapToBufferChoice(settings.ShareBufferSeconds);
            settings.SubtitleScale = Math.Clamp(Math.Round(settings.SubtitleScale * 100) / 100, 0.6, 2.0);
            settings.Shortcuts = ShortcutCatalog.Normalize(settings.Shortcuts);
            var migratedShortcut = MigrateFullscreenShortcut(settings);
            if (migratedSmoothMotion || migratedShortcut || migratedHdrMode ||
                migratedDisplay)
                Save(settings);
            settings.RecentFiles ??= new List<string>();
            settings.RecentFiles = settings.RecentFiles
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();
            settings.RifeScale = RifeTuningService.ClampScale(settings.RifeScale);
            settings.AudioEqTarget = AudioDsp.NormalizeTarget(settings.AudioEqTarget);
            settings.AudioEqPreset = AudioDsp.NormalizePreset(settings.AudioEqPreset);
            // Every target's curve is repaired and clamped, not just the one the
            // sliders are showing: all of them are applied at once.
            ClampCurve(AudioDsp.Curve(settings, AudioDsp.AllTarget));
            for (var channel = 0; channel < AudioDsp.MaxChannels; channel++)
                ClampCurve(AudioDsp.Curve(settings, AudioDsp.ChannelTarget(channel)));
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    private static void ClampCurve(double[] curve)
    {
        for (var i = 0; i < curve.Length; i++)
            curve[i] = Math.Clamp(Math.Round(curve[i] * 2) / 2, -12, 12);
    }

    /// <summary>
    /// 0.60.75 shrinks the capability list to Auto and Manual. A DisplayHDR tier
    /// that was stored becomes Manual with that tier's peak - the tier's black is
    /// not carried over, because it was the certification minimum rather than this
    /// panel's black - and OLED becomes Manual with a black of 0, which now means
    /// infinite contrast. A file written before that meaning existed used 0 for
    /// "unset", so a peak-only Manual entry from such a file gets the panel's own
    /// black written in once instead of silently turning infinite.
    /// </summary>
    private static bool MigrateDisplayCapability(AppSettings settings, int storedVersion)
    {
        var changed = false;
        var wasOled = settings.HdrDisplay == HdrDisplayProfile.Oled;

        if (Array.IndexOf(HdrTiers.All, settings.HdrDisplay) >= 0)
        {
            var (peak, _) = DisplayHdrService.TierPair(settings.HdrDisplay);
            if (settings.HdrDisplayPeakNits < 100)
                settings.HdrDisplayPeakNits = (int)Math.Round(peak);

            settings.HdrDisplay = HdrDisplayProfile.Manual;
            changed = true;
        }
        else if (wasOled)
        {
            // Infinite contrast is black 0 inside Manual now; the peak comes from
            // the panel, exactly as the OLED row resolved it.
            if (settings.HdrDisplayPeakNits < 100)
                settings.HdrDisplayPeakNits = (int)Math.Round(
                    DisplayHdrService.ResolveCapability(HdrDisplayProfile.Auto, 0).PeakNits);

            settings.HdrDisplayBlackNits = 0;
            settings.HdrDisplay = HdrDisplayProfile.Manual;
            changed = true;
        }
        else if (storedVersion < 3 &&
                 settings.HdrDisplay == HdrDisplayProfile.Manual &&
                 settings.HdrDisplayPeakNits >= 100 &&
                 settings.HdrDisplayBlackNits <= 0)
        {
            var black = DisplayHdrService.ResolveCapability(HdrDisplayProfile.Auto, 0).BlackNits;
            if (black <= 0 || black >= settings.HdrDisplayPeakNits)
                black = settings.HdrDisplayPeakNits / 1000.0;

            settings.HdrDisplayBlackNits = Math.Round(black, 4);
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// The shipped fullscreen key used to be F11. Move that old default to
    /// Enter once, unless the user gave F11 to a different action.
    /// </summary>
    private static bool MigrateFullscreenShortcut(AppSettings settings)
    {
        if (!settings.Shortcuts.TryGetValue("fullscreen", out var key) ||
            !string.Equals(key, "F11", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (settings.Shortcuts.Any(pair =>
                !string.Equals(pair.Key, "fullscreen", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(pair.Value, "F11", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        settings.Shortcuts["fullscreen"] = "Enter";
        settings.Shortcuts = ShortcutCatalog.Normalize(settings.Shortcuts);
        return true;
    }

    /// <summary>
    /// HDR used to be three independent booleans (correction, dynamic,
    /// passthrough) that could contradict each other. Fold them into one mode,
    /// keeping the old precedence: passthrough won over correction, and
    /// correction-off meant mpv's own tone mapping.
    /// </summary>
    private static (HdrMode Mode, bool Migrated) ReadHdrMode(string json, AppSettings settings)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (settings.HdrMode, false);

            // The schema version is read in the same pass, so the mode's raw
            // value is kept until the loop ends and the version is known.
            var schemaVersion = 1;
            var modeFound = false;
            var modeName = (string?)null;
            var modeNumber = (int?)null;
            var passthroughFound = false;
            var passthrough = false;
            var correctionFound = false;
            var correction = true;
            var dynamicFound = false;

            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name.ToLowerInvariant())
                {
                    case "settingsversion":
                        if (property.Value.TryGetInt32(out var version))
                            schemaVersion = version;
                        break;
                    case "hdrmode":
                        modeFound = true;
                        if (property.Value.ValueKind == JsonValueKind.String)
                            modeName = property.Value.GetString()?.Trim().ToLowerInvariant();
                        else if (property.Value.ValueKind == JsonValueKind.Number &&
                                 property.Value.TryGetInt32(out var number))
                            modeNumber = number;
                        break;
                    case "hdrpassthroughenabled":
                        passthroughFound = true;
                        passthrough = property.Value.ValueKind != JsonValueKind.False;
                        break;
                    case "hdrcorrectionenabled":
                        correctionFound = true;
                        correction = property.Value.ValueKind != JsonValueKind.False;
                        break;
                    case "hdrdynamictonemapping":
                        // Dynamic/Static both fold into Dynamic now; the key
                        // only matters because its presence means a legacy
                        // file that needs the v2 save.
                        dynamicFound = true;
                        break;
                }
            }

            if (modeFound)
            {
                // Strings are unambiguous. Numbers use the file's schema: in
                // v1, 0/1/2 were Auto/Dynamic/Static and 3/4 Passthrough/Off;
                // in v2, 0/1 are Dynamic/Off.
                var mapped = modeName switch
                {
                    "off" or "passthrough" => HdrMode.Off,
                    "auto" or "dynamic" or "static" => HdrMode.Dynamic,
                    _ => (HdrMode?)null
                };
                if (mapped is null && modeNumber is { } number)
                {
                    mapped = schemaVersion < 2
                        ? number is 3 or 4 ? HdrMode.Off : HdrMode.Dynamic
                        : number == 1 ? HdrMode.Off : HdrMode.Dynamic;
                }

                if (mapped is { } value)
                    return (value, schemaVersion < 2 || value != settings.HdrMode);
            }

            // Old files had three independent booleans. Passthrough wins over
            // correction, and Static is now just Dynamic; Off is the only
            // untouched path left.
            if (passthroughFound)
                return (passthrough || !correction ? HdrMode.Off : HdrMode.Dynamic, true);

            if (correctionFound)
                return (correction ? HdrMode.Dynamic : HdrMode.Off, true);

            if (dynamicFound)
                return (HdrMode.Dynamic, true);

            // A v1 file that carries no HDR key at all still needs its schema
            // bumped once, so the next load reads the two-mode ordering.
            return (settings.HdrMode, schemaVersion < 2);
        }
        catch
        {
            return (settings.HdrMode, false);
        }
    }

    /// <summary>
    /// Smooth Motion used to be a single on/off switch. Map the old boolean
    /// (and the even older frame factor) onto the three-mode setting.
    /// </summary>
    private static (FrameGenerationMode Mode, bool Migrated) ReadSmoothMotion(
        string json,
        AppSettings settings)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (settings.SmoothMotion, false);

            var modeFound = false;
            var legacyEnabledFound = false;
            var legacyEnabled = true;
            var legacyFactorFound = false;
            var legacyFactor = 1;

            foreach (var property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, nameof(AppSettings.SmoothMotion), StringComparison.OrdinalIgnoreCase))
                {
                    modeFound = true;
                }
                else if (string.Equals(property.Name, "FrameGenerationEnabled", StringComparison.OrdinalIgnoreCase))
                {
                    legacyEnabledFound = true;
                    legacyEnabled = property.Value.ValueKind != JsonValueKind.False;
                }
                else if (string.Equals(property.Name, "FrameGenerationFactor", StringComparison.OrdinalIgnoreCase) &&
                         property.Value.TryGetInt32(out var factor))
                {
                    legacyFactorFound = true;
                    legacyFactor = factor;
                }
            }

            if (modeFound)
                return (settings.SmoothMotion, false);

            if (legacyEnabledFound)
            {
                return (legacyEnabled
                    ? FrameGenerationMode.Advanced
                    : FrameGenerationMode.Off, true);
            }

            if (legacyFactorFound)
            {
                return (legacyFactor > 1
                    ? FrameGenerationMode.Advanced
                    : FrameGenerationMode.Off, true);
            }

            return (settings.SmoothMotion, false);
        }
        catch
        {
            return (settings.SmoothMotion, false);
        }
    }

    public void Save(AppSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var temp = SettingsPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, SettingsPath, overwrite: true);
        }
        catch
        {
            // Settings are best-effort; never crash the player over them.
        }
    }
}
