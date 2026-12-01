using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SavitarPlayer.Services;

/// <summary>
/// What the panel can do, independent of whether Windows is currently feeding
/// it HDR. One selection drives both output paths: the SDR tone map's
/// <c>target-peak</c>/<c>target-contrast</c> and the HDR path's target peak.
/// </summary>
public enum HdrDisplayProfile
{
    /// <summary>Read the EDID HDR static-metadata block, fall back to HDR10.</summary>
    Auto = 0,
    DisplayHdr400 = 1,
    DisplayHdr400TrueBlack = 2,
    DisplayHdr500 = 3,
    DisplayHdr600 = 4,
    DisplayHdr1000 = 5,
    DisplayHdr1400 = 6,
    /// <summary>Infinite contrast; peak from EDID when present, else 600.</summary>
    Oled = 7,
    /// <summary>Peak from <see cref="AppSettings.HdrDisplayPeakNits"/>.</summary>
    Manual = 8
}

public static class HdrTiers
{
    /// <summary>
    /// The VESA DisplayHDR certification rows, in ascending peak. They are
    /// starting points for a calibration, not a claim about the panel: the black
    /// in each pair is the certification minimum, which on a real panel is far
    /// worse than the black the panel has.
    /// </summary>
    public static readonly HdrDisplayProfile[] All =
    {
        HdrDisplayProfile.DisplayHdr400,
        HdrDisplayProfile.DisplayHdr400TrueBlack,
        HdrDisplayProfile.DisplayHdr500,
        HdrDisplayProfile.DisplayHdr600,
        HdrDisplayProfile.DisplayHdr1000,
        HdrDisplayProfile.DisplayHdr1400
    };

    public static string Label(HdrDisplayProfile tier) => tier switch
    {
        HdrDisplayProfile.DisplayHdr400 => "400",
        HdrDisplayProfile.DisplayHdr400TrueBlack => "400 TB",
        HdrDisplayProfile.DisplayHdr500 => "500",
        HdrDisplayProfile.DisplayHdr600 => "600",
        HdrDisplayProfile.DisplayHdr1000 => "1000",
        HdrDisplayProfile.DisplayHdr1400 => "1400",
        _ => "tier"
    };

    public static string Name(HdrDisplayProfile tier) => tier switch
    {
        HdrDisplayProfile.DisplayHdr400 => "DisplayHDR 400",
        HdrDisplayProfile.DisplayHdr400TrueBlack => "DisplayHDR 400 True Black",
        HdrDisplayProfile.DisplayHdr500 => "DisplayHDR 500",
        HdrDisplayProfile.DisplayHdr600 => "DisplayHDR 600",
        HdrDisplayProfile.DisplayHdr1000 => "DisplayHDR 1000",
        HdrDisplayProfile.DisplayHdr1400 => "DisplayHDR 1400",
        _ => "DisplayHDR"
    };
}

public enum HdrCapabilitySource
{
    Unknown = 0,
    Os = 1,
    Edid = 2,
    User = 3,
    Baseline = 4,
    /// <summary>The nominal black floor an HDR output is given (0.50.9).</summary>
    Nominal = 5
}

/// <summary>
/// Resolved target capability. <see cref="Contrast"/> is the display's
/// peak:black ratio, or <see cref="double.PositiveInfinity"/> for OLED;
/// <see cref="BlackNits"/> is derived from the same pair and is what the card
/// shows. <see cref="PeakVerified"/> is true only for a value the measurement
/// harness can actually see, so an EDID or tier value is a declared capability,
/// not a measurement. The harness reads the composited PQ signal, never the
/// light a panel emits (0.50.11 widened it from the 10-bit composite to the
/// 16-bit one, which reads highlights to thousands of nits but still cannot see
/// the panel), so 160 stays the conservative cutoff it was in 0.48.8.
/// </summary>
public readonly record struct DisplayCapability(
    double PeakNits,
    double BlackNits,
    double Contrast,
    double SdrWhiteNits,
    HdrCapabilitySource PeakSource,
    HdrCapabilitySource BlackSource,
    HdrCapabilitySource WhiteSource,
    bool PeakVerified)
{
    public static readonly DisplayCapability Baseline = new(
        1000, 1.0, 1000, 80,
        HdrCapabilitySource.Baseline, HdrCapabilitySource.Baseline,
        HdrCapabilitySource.Baseline, false);

    public static string SourceLabel(HdrCapabilitySource source) => source switch
    {
        HdrCapabilitySource.Os => "OS",
        HdrCapabilitySource.Edid => "EDID",
        HdrCapabilitySource.User => "user",
        HdrCapabilitySource.Baseline => "HDR10 baseline",
        HdrCapabilitySource.Nominal => "nominal",
        _ => "unknown"
    };
}

/// <summary>
/// What Windows reports about the active display's advanced-colour (HDR)
/// state. <see cref="Known"/> is false when the query itself failed, which is
/// treated as "not HDR" so a broken probe can only ever fall back to tone
/// mapping - never to sending an SDR desktop an HDR signal.
/// </summary>
public readonly record struct DisplayHdrState(
    bool Known,
    bool Supported,
    bool Enabled,
    int BitsPerColorChannel,
    double SdrWhiteNits,
    string MonitorName,
    string DevicePath,
    double EdidPeakNits,
    double EdidBlackNits)
{
    public static readonly DisplayHdrState Unknown =
        new(false, false, false, 0, 0, string.Empty, string.Empty, 0, 0);

    /// <summary>
    /// Whether the EDID block produced a usable peak/black pair. The bounds
    /// reject a nonsensical peak and a black that is not darker than the peak.
    /// The top of the range is the top of PQ itself (10,000 nit): 2026 mini-LED
    /// sets measure 3,000-4,700 nit in the highlight window, so a 2,000-nit gate
    /// threw away the peak of every display that needed it most.
    /// </summary>
    public bool HasEdidCapability =>
        EdidPeakNits >= DisplayHdrService.MinPeakNits &&
        EdidPeakNits <= DisplayHdrService.MaxPeakNits &&
        EdidBlackNits > 0 && EdidBlackNits < EdidPeakNits / 10;

    /// <summary>Short form for the HDR card: "HDR · 10-bit · white 200 nit".</summary>
    public string Describe()
    {
        if (!Known)
            return LocalizationService.T("Display: HDR probe unavailable (the HDR10 baseline is used)");
        if (!Supported)
            return LocalizationService.T("Display: SDR only · HDR not supported");
        if (!Enabled)
            return LocalizationService.T(Supported
                ? "Display: SDR mode · HDR available in Windows"
                : "Display: SDR");

        var white = SdrWhiteNits > 0
            ? LocalizationService.Format(" · SDR white {0} nit", SdrWhiteNits.ToString("0"))
            : string.Empty;
        var bits = BitsPerColorChannel > 0
            ? LocalizationService.Format(" · {0}-bit", BitsPerColorChannel)
            : string.Empty;
        return LocalizationService.Format("Display: HDR on{0}{1}", bits, white);
    }

    /// <summary>What the panel itself declares, for the line under the card.</summary>
    public string DescribePanel()
    {
        if (!Known)
            return LocalizationService.T("Panel: not detected");
        if (!HasEdidCapability)
            return LocalizationService.T("Panel: no HDR static metadata in EDID");
        return LocalizationService.Format("Panel: {0} nit peak · black {1}",
            EdidPeakNits.ToString("0"), EdidBlackNits.ToString("0.###"));
    }
}

/// <summary>
/// Reads the active display's advanced-colour state through the CCD API.
/// The monitor is the authority on whether HDR is on, so the app asks it
/// instead of asking the user to pick passthrough by hand.
/// </summary>
public static class DisplayHdrService
{
    private const uint QdcOnlyActivePaths = 2;
    private const uint GetTargetName = 2;
    private const uint GetAdvancedColorInfo = 9;
    private const uint GetAdvancedColorInfo2 = 15;

    /// <summary>The active modes `DISPLAYCONFIG_ADVANCED_COLOR_MODE` names.</summary>
    private const uint AdvancedColorModeHdr = 2;

    /// <summary>
    /// Whether the desktop is being fed HDR. The active colour mode is the answer
    /// when the driver reports one: the older query's enabled bit is sticky and
    /// read 1 on this PC while Windows' own display page said Standard dynamic
    /// range, the encoding was RGB and the SDR white stood at its 80-nit default,
    /// so the player took the HDR path on an SDR desktop and the card showed the
    /// nominal 0.0006 floor beside a panel's own 0.201 (2026-12-01). The bit is
    /// still the fallback for a system whose CCD API predates the mode field.
    /// </summary>
    public static bool IsHdrActive(bool hasActiveMode, uint activeColorMode, uint value)
        => hasActiveMode
            ? activeColorMode == AdvancedColorModeHdr
            : (value & 2) != 0;
    private const uint GetSdrWhiteLevel = 11;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public uint RefreshRateNumerator;
        public uint RefreshRateDenominator;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo
    {
        public PathSourceInfo SourceInfo;
        public PathTargetInfo TargetInfo;
        public uint Flags;
    }

    /// <summary>The mode blob is a 48-byte union; sized exactly, as the API requires.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        public ulong Union0, Union1, Union2, Union3, Union4, Union5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdvancedColorInfo
    {
        public DeviceInfoHeader Header;
        public uint Value;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
    }

    /// <summary>
    /// `DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2` (type 15): the same bits as the
    /// older query plus `activeColorMode`, which says what the desktop is *being
    /// fed*. The older query's enabled bit is sticky - it reads 1 on this PC
    /// while Windows' own display page says Standard dynamic range and the SDR
    /// white reads 80 nit - so the player used to take the HDR path on an SDR
    /// desktop (2026-12-01).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct AdvancedColorInfo2
    {
        public DeviceInfoHeader Header;
        public uint Value;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
        public uint ActiveColorMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SdrWhiteLevelInfo
    {
        public DeviceInfoHeader Header;
        public uint SdrWhiteLevel;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetDeviceName
    {
        public DeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string FriendlyName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DevicePath;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPath, out uint numMode);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPath,
        [Out] PathInfo[] paths,
        ref uint numMode,
        [Out] ModeInfo[] modes,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName info);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo info);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo2 info);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SdrWhiteLevelInfo info);

    private static DisplayHdrState _cached = DisplayHdrState.Unknown;
    private static DateTime _cachedAt = DateTime.MinValue;
    private static readonly object Gate = new();

    /// <summary>
    /// Last known display state. Re-queried at most once per two seconds: the
    /// user can flip HDR in Windows while the player is open, and a query is a
    /// few pointer-chasing calls rather than anything worth caching for long.
    /// </summary>
    public static DisplayHdrState Current()
    {
        lock (Gate)
        {
            if (DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(2))
                return _cached;

            _cached = Query();
            _cachedAt = DateTime.UtcNow;
            return _cached;
        }
    }

    /// <summary>Forces the next <see cref="Current"/> call to re-query.</summary>
    public static void Invalidate()
    {
        lock (Gate)
            _cachedAt = DateTime.MinValue;
    }

    private static DisplayHdrState Query()
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0)
                return DisplayHdrState.Unknown;

            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return DisplayHdrState.Unknown;

            for (var i = 0; i < pathCount; i++)
            {
                var target = paths[i].TargetInfo;
                if (target.TargetAvailable == 0)
                    continue;

                var colour = new AdvancedColorInfo
                {
                    Header = new DeviceInfoHeader
                    {
                        Type = GetAdvancedColorInfo,
                        Size = (uint)Marshal.SizeOf<AdvancedColorInfo>(),
                        AdapterId = target.AdapterId,
                        Id = target.Id
                    }
                };

                if (DisplayConfigGetDeviceInfo(ref colour) != 0)
                    return DisplayHdrState.Unknown;

                // Which colour mode is actually active. This is the answer whenever
                // the driver offers it: the enabled bit above is sticky and read 1
                // on this PC with the desktop in SDR (Windows' own display page said
                // Standard dynamic range, the SDR white read 80 nit), which sent an
                // SDR desktop down the HDR path (2026-12-01).
                var active = new AdvancedColorInfo2
                {
                    Header = new DeviceInfoHeader
                    {
                        Type = GetAdvancedColorInfo2,
                        Size = (uint)Marshal.SizeOf<AdvancedColorInfo2>(),
                        AdapterId = target.AdapterId,
                        Id = target.Id
                    }
                };
                var hasActiveMode = DisplayConfigGetDeviceInfo(ref active) == 0;

                var white = new SdrWhiteLevelInfo
                {
                    Header = new DeviceInfoHeader
                    {
                        Type = GetSdrWhiteLevel,
                        Size = (uint)Marshal.SizeOf<SdrWhiteLevelInfo>(),
                        AdapterId = target.AdapterId,
                        Id = target.Id
                    }
                };

                var whiteNits = 0.0;
                if (DisplayConfigGetDeviceInfo(ref white) == 0)
                    whiteNits = white.SdrWhiteLevel * 80.0 / 1000.0;

                var name = new TargetDeviceName
                {
                    Header = new DeviceInfoHeader
                    {
                        Type = GetTargetName,
                        Size = (uint)Marshal.SizeOf<TargetDeviceName>(),
                        AdapterId = target.AdapterId,
                        Id = target.Id
                    },
                    FriendlyName = string.Empty,
                    DevicePath = string.Empty
                };

                var named = DisplayConfigGetDeviceInfo(ref name) == 0;
                var monitor = named ? name.FriendlyName ?? string.Empty : string.Empty;
                var devicePath = named ? name.DevicePath ?? string.Empty : string.Empty;

                // The HDR static-metadata block is the only place a panel
                // declares its own peak and black. It is read here, once per
                // probe, so every consumer gets the same pair.
                var (edidPeak, edidBlack) = ReadEdidHdr(devicePath);

                return new DisplayHdrState(
                    Known: true,
                    Supported: (colour.Value & 1) != 0,
                    Enabled: IsHdrActive(hasActiveMode, active.ActiveColorMode, colour.Value),
                    BitsPerColorChannel: (int)colour.BitsPerColorChannel,
                    SdrWhiteNits: whiteNits,
                    MonitorName: monitor,
                    DevicePath: devicePath,
                    EdidPeakNits: edidPeak,
                    EdidBlackNits: edidBlack);
            }
        }
        catch
        {
            // Best-effort: a failed probe must never affect playback.
        }

        return DisplayHdrState.Unknown;
    }

    /// <summary>
    /// The contrast an HDR output is given: high enough that the mapper does
    /// not lift shadows away from the signal it was handed. Measured on the
    /// chart, the panel's own 2315:1 black brightened an 18-nit patch 36 %
    /// (16.5 -> 22.5) while this floor reads 17.4 against 18.0 untouched.
    /// </summary>
    private const double HdrOutputContrast = 800_000;

    /// <summary>
    /// Resolves the target capability. Auto trusts the EDID pair only when it
    /// is inside the plausible range; a specific tier is the user's own
    /// override; Manual uses the typed peak and black floor. The HDR10 baseline (1000 nits,
    /// 1000:1, 80-nit reference white) is the final fallback. On an HDR output
    /// Auto takes the panel's declared peak, a tier or typed peak is kept as
    /// picked, and the black floor is the nominal one (see
    /// <see cref="ResolveDeclared"/>).
    /// </summary>
    public static DisplayCapability ResolveCapability(
        HdrDisplayProfile profile,
        int manualNits,
        double manualBlackNits = 0)
        => ResolveCapability(profile, manualNits, manualBlackNits, Current());

    public static DisplayCapability ResolveCapability(
        HdrDisplayProfile profile,
        int manualNits,
        double manualBlackNits,
        DisplayHdrState display)
    {
        var declared = ResolveDeclared(profile, manualNits, manualBlackNits, display);

        // An HDR desktop is its own destination: the signal arrives in the
        // panel's gamut and transfer, so the only question is which peak the
        // panel declares and how dark its floor is. Take the peak and the
        // nominal floor (0.50.9). Measured on the chart, the panel's real black
        // is the aggressive end - it lifts an 18-nit patch 36 % above the
        // untouched signal - while 465 nit against that floor reads 17.4 / 92.2
        // against 18.0 / 93.0 untouched. OLED keeps its infinite contrast.
        //
        // A pick the user made - a DisplayHDR tier or typed nits - is the peak
        // this path hands mpv, exactly as it does on an SDR desktop; only Auto
        // defers to the panel's own declaration. Resolving every tier back to
        // the EDID peak here left six of the nine choices changing nothing on
        // an HDR output, which is what the card was reporting: the same 465 nit
        // for Auto, 400, 500, 600, 1000 and 1400.
        if (!display.Enabled || !display.HasEdidCapability ||
            double.IsPositiveInfinity(declared.Contrast))
            return declared;

        var userPeak = profile != HdrDisplayProfile.Auto &&
                       declared.PeakSource == HdrCapabilitySource.User;
        // A typed black floor is the same kind of pick as a typed peak: it
        // reaches mpv as target-contrast rather than the nominal floor, else
        // typing it would do nothing on an HDR output - exactly the defect
        // 0.50.10 fixed for the peak. Auto keeps the nominal 800,000:1.
        var userBlack = profile == HdrDisplayProfile.Manual &&
                        declared.BlackSource == HdrCapabilitySource.User;
        var peak = userPeak ? declared.PeakNits : display.EdidPeakNits;
        return Build(peak, userBlack ? declared.BlackNits : peak / HdrOutputContrast,
            userPeak ? HdrCapabilitySource.User : HdrCapabilitySource.Edid,
            userBlack ? HdrCapabilitySource.User : HdrCapabilitySource.Nominal,
            display);
    }

    private static DisplayCapability ResolveDeclared(
        HdrDisplayProfile profile,
        int manualNits,
        double manualBlackNits,
        DisplayHdrState display)
    {
        if (profile == HdrDisplayProfile.Manual &&
            manualNits is >= (int)MinPeakNits and <= (int)MaxPeakNits)
        {
            // A floor of zero is infinite contrast - a black no light leaves the
            // panel with - which is the one thing OLED could say that no number
            // could. Keeping it inside Manual means the capability list does not
            // need a row for it and nothing is lost (0.60.75). Settings written
            // before this round stored 0 for "unset" instead; Load() rewrites
            // those to the panel's own black once, so 0 only ever means infinite
            // from here on.
            if (manualBlackNits <= 0)
                return Build(manualNits, 0, HdrCapabilitySource.User,
                    HdrCapabilitySource.User, display);

            // A typed floor wins over the panel's declaration. A floor at or above
            // the peak is not a floor, so it is ignored rather than inverted.
            var typedBlack = manualBlackNits is >= 0.0001 and <= 100 &&
                             manualBlackNits < manualNits;
            var black = typedBlack
                ? manualBlackNits
                : display.HasEdidCapability && display.EdidBlackNits < manualNits
                    ? display.EdidBlackNits
                    : manualNits / 1000.0;
            return Build(manualNits, black,
                HdrCapabilitySource.User,
                typedBlack
                    ? HdrCapabilitySource.User
                    : display.HasEdidCapability
                        ? HdrCapabilitySource.Edid
                        : HdrCapabilitySource.Baseline,
                display);
        }

        // Manual with no usable nits is not a capability claim; fall through to
        // Auto rather than pinning the HDR10 baseline and calling it the user's.
        if (profile == HdrDisplayProfile.Manual)
            profile = HdrDisplayProfile.Auto;

        if (profile == HdrDisplayProfile.Oled)
        {
            // OLED is the one tier whose black is genuinely zero; its peak is
            // the panel's own declaration when there is one, else a typical
            // 600-nit OLED value rather than a made-up 1000.
            var peak = display.HasEdidCapability ? display.EdidPeakNits : 600.0;
            return Build(peak, 0,
                display.HasEdidCapability ? HdrCapabilitySource.Edid : HdrCapabilitySource.User,
                HdrCapabilitySource.User,
                display);
        }

        if (profile != HdrDisplayProfile.Auto)
        {
            // Nominal VESA tier values. The black levels are the certification
            // minimums, not measurements of this panel; the status line names
            // the source so they are not mistaken for one. The list is no longer
            // offered as a capability of its own - a tier is a preset pair the
            // calibration card fills in (0.60.75) - but a settings file written
            // by an older build still resolves through it until it is migrated.
            var (peak, black) = profile is HdrDisplayProfile.Oled or HdrDisplayProfile.Manual
                ? (1000.0, 1.0)
                : TierPair(profile);

            return Build(peak, black, HdrCapabilitySource.User,
                HdrCapabilitySource.User, display);
        }

        if (display.HasEdidCapability)
            return Build(display.EdidPeakNits, display.EdidBlackNits,
                HdrCapabilitySource.Edid, HdrCapabilitySource.Edid, display);

        return Build(DisplayCapability.Baseline.PeakNits,
            DisplayCapability.Baseline.BlackNits,
            HdrCapabilitySource.Baseline, HdrCapabilitySource.Baseline,
            display);
    }

    /// <summary>
    /// The pair the card's `Compressed 100` chip applies: the dimmest peak the
    /// sliders allow and a black of zero. It is what listening to a film with
    /// no local dimming actually wants - shadows left alone and highlights held
    /// down - but it is a look, not a measurement of the panel, which is why it
    /// is named after what it does rather than after a display standard
    /// (2026-12-01).
    /// </summary>
    public static readonly (double Peak, double Black) CompressedPair = (MinPeakNits, 0);

    /// <summary>Where the floor came from, in the card's own words: the nominal
    /// floor is quoted as the ratio it stands for, the panel's own pair as the
    /// ratio the EDID declares, and a typed or fallback value by name. This is
    /// the line that answers "why is this not the 0.201 my monitor prints?"
    /// without anybody having to ask (2026-12-01).</summary>
    public static string FloorSource(DisplayCapability capability)
        => capability.BlackSource switch
        {
            HdrCapabilitySource.Nominal => LocalizationService.Format(
                "nominal {0}:1", Ratio(capability.Contrast)),
            HdrCapabilitySource.Edid => LocalizationService.Format(
                "the panel's own {0}:1", Ratio(capability.Contrast)),
            HdrCapabilitySource.User => LocalizationService.T("typed"),
            HdrCapabilitySource.Os => LocalizationService.T("from Windows"),
            _ => LocalizationService.T("HDR10 baseline")
        };

    /// <summary>A contrast ratio as the card prints it: whole numbers with their
    /// thousands separated, or the word for an OLED's infinite black.</summary>
    public static string Ratio(double contrast)
        => double.IsPositiveInfinity(contrast)
            ? LocalizationService.T("infinite")
            : contrast.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>The VESA certification pair for a tier: peak nits and the
    /// certification-minimum black. The calibration card's presets and the
    /// resolver read the same table, so a preset fills in exactly what the tier
    /// used to mean.</summary>
    /// <summary>The range a peak may take: 100 nit is dimmer than any HDR panel,
    /// and 10,000 nit is the top of the PQ signal itself.</summary>
    public const double MinPeakNits = 100;

    public const double MaxPeakNits = 10_000;

    public static (double Peak, double Black) TierPair(HdrDisplayProfile tier) => tier switch
    {
        HdrDisplayProfile.DisplayHdr400 => (400.0, 0.4),
        HdrDisplayProfile.DisplayHdr400TrueBlack => (400.0, 0.0005),
        HdrDisplayProfile.DisplayHdr500 => (500.0, 0.1),
        HdrDisplayProfile.DisplayHdr600 => (600.0, 0.1),
        HdrDisplayProfile.DisplayHdr1000 => (1000.0, 0.05),
        HdrDisplayProfile.DisplayHdr1400 => (1400.0, 0.02),
        _ => (1000.0, 1.0)
    };

    private static DisplayCapability Build(
        double peak,
        double black,
        HdrCapabilitySource peakSource,
        HdrCapabilitySource blackSource,
        DisplayHdrState display)
    {
        peak = Math.Clamp(peak, MinPeakNits, MaxPeakNits);

        // Windows reports 80 nits on a desktop it is not driving in HDR; that
        // is the legacy SDR reference, not this panel's measured white. Only
        // an HDR desktop's configured white (>= 100 nit) is taken as an OS
        // value; otherwise the standard 80-nit reference is used and labelled.
        var osWhite = display.Enabled && display.SdrWhiteNits is >= 100 and <= 1000;
        var white = osWhite ? display.SdrWhiteNits : 80.0;
        var whiteSource = osWhite ? HdrCapabilitySource.Os : HdrCapabilitySource.Baseline;

        // The peak can never sit below the reference white it is anchored to: a
        // target peak under the white maps a signal into a range that is inside
        // out, so nothing above the peak can be placed and the curve has no
        // headroom to work with. The slider's floor is 100 nit, which is below
        // the white a high Windows SDR-brightness setting reports, so the pair
        // is held here rather than left inverted (2026-12-01).
        peak = Math.Clamp(Math.Max(peak, white), MinPeakNits, MaxPeakNits);

        black = black <= 0 ? 0 : Math.Clamp(black, 0.0001, peak);
        var contrast = black <= 0 ? double.PositiveInfinity : peak / black;

        // A declared higher peak is usable but not a measurement: the harness
        // reads the signal, not the panel's light, so 160 (the 10-bit capture's
        // own limit) stays the cutoff even though the wide capture now reads
        // above it. The source label and this flag say which one a value is.
        var verified = peak <= 160 && peakSource is HdrCapabilitySource.Edid or HdrCapabilitySource.Os;
        return new DisplayCapability(peak, black, contrast, white,
            peakSource, blackSource, whiteSource, verified);
    }

    /// <summary>
    /// Reads the CTA-861 HDR Static Metadata Data Block from the monitor's
    /// EDID. The CCD device path names the registry instance, so the read is
    /// the panel's own declaration rather than a name match. Returns (0,0)
    /// when the block or the path is absent.
    /// </summary>
    private static (double PeakNits, double BlackNits) ReadEdidHdr(string devicePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(devicePath))
                return (0, 0);

            var parts = devicePath.Split('#');
            if (parts.Length < 3 || parts[1].Length == 0 || parts[2].Length == 0)
                return (0, 0);

            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}\Device Parameters");
            if (key?.GetValue("EDID") is not byte[] edid || edid.Length < 128)
                return (0, 0);

            // EDID header, so a wrong registry instance cannot be parsed.
            if (edid[0] != 0x00 || edid[1] != 0xFF || edid[7] != 0x00)
                return (0, 0);

            for (var offset = 128; offset + 128 <= edid.Length; offset += 128)
            {
                // CTA-861 extension: byte 2 is the revision, byte 3 the DTD
                // offset. 0 means "no DTDs", and the data block collection then
                // runs to byte 126 of the block.
                if (edid[offset] != 0x02 || edid[offset + 2] < 3)
                    continue;

                var dtdOffset = edid[offset + 3];
                var dataEnd = dtdOffset is >= 4 and <= 127
                    ? offset + dtdOffset
                    : offset + 127;
                var i = offset + 4;
                while (i + 1 < dataEnd)
                {
                    var header = edid[i];
                    var tag = header >> 5;
                    var length = header & 0x1F;
                    if (length == 0 || i + 1 + length > dataEnd)
                        break;

                    // tag 7 = extended; extended tag 6 = HDR static metadata.
                    // Payload: 06 EOTF SM max maxFALL min, so a length of 6
                    // puts the max at i+4 and the min at i+6 (not i+5).
                    if (tag == 7 && edid[i + 1] == 0x06 && length >= 6)
                    {
                        var maxCode = edid[i + 4];
                        var minCode = edid[i + 6];
                        var peak = 50.0 * Math.Pow(2, maxCode / 32.0);
                        var black = peak * Math.Pow(minCode / 255.0, 2) / 100.0;
                        return (peak, black);
                    }

                    i += 1 + length;
                }
            }
        }
        catch
        {
            // EDID is a hint, not a requirement.
        }

        return (0, 0);
    }
}

/// <summary>
/// Turns an <see cref="HdrMode"/> plus the content and display facts into the
/// flags the player and mpv actually use, and carries the resolved panel
/// capability with them. Kept in one place so the launch options, the live
/// apply path and the status line cannot disagree.
/// </summary>
public static class HdrPlan
{
    public readonly record struct Result(
        bool Correction,
        bool Passthrough,
        bool NativeHdr,
        DisplayCapability Display);

    public static Result Resolve(
        HdrMode mode,
        bool hdrContent,
        DisplayHdrState display,
        DisplayCapability capability)
    {
        // SDR content has no HDR signal to convert or hand over, so no mode may
        // touch the picture. Passing SDR codes through a PQ surface was the one
        // combination that came out darker on an HDR desktop, because the
        // display reads gamma-encoded codes as PQ.
        if (!hdrContent)
            return new Result(false, false, false, capability);

        // Off / Passthrough is the user's own choice on every desktop: nothing
        // of the player's colour stage runs. On an HDR desktop that shows the
        // native signal; on an SDR desktop the codes leave unmapped, which is
        // what the card warns about rather than silently overriding the pick.
        var passthrough = mode == HdrMode.Off;
        var correction = mode == HdrMode.Dynamic;

        // HDR content on a desktop that is already in HDR keeps the HDR
        // swapchain in every mode, including Off: handing mpv an SDR surface and
        // letting Windows stretch it into HDR is the flat, dark picture the Off
        // mode used to give on an HDR display.
        var nativeHdr = display.Enabled;
        return new Result(correction, passthrough, nativeHdr, capability);
    }

    /// <summary>
    /// The mode that runs is the mode that was picked; nothing is silently
    /// substituted for it. The card explains what a pick means on this display
    /// instead of the selector disagreeing with the plan.
    /// </summary>
    public static HdrMode Effective(HdrMode mode, bool hdrContent, DisplayHdrState display)
        => mode;

    /// <summary>
    /// Whether a mode can do anything at all here. SDR content disables the
    /// selector entirely; for HDR content both entries are selectable on any
    /// desktop, because Off / Passthrough is a real choice (native on an HDR
    /// desktop, unmapped on an SDR one) and the card names which one is live.
    /// </summary>
    public static bool IsAvailable(HdrMode mode, bool hdrContent, DisplayHdrState display)
        => hdrContent && (mode == HdrMode.Dynamic || mode == HdrMode.Off);

    public static string Label(HdrMode mode) => mode switch
    {
        HdrMode.Dynamic => "Dynamic tone map",
        _ => "Off / Passthrough"
    };
}
