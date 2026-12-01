using System.IO;
using Microsoft.Win32;

namespace SavitarPlayer.Services;

/// <summary>
/// The System theme: the one palette the player does not ship as a file. It is
/// read from Windows each time it is applied - the personalisation accent and
/// whether apps run light or dark - so a changed Windows accent is picked up
/// the next time the card is clicked, without the player restarting or the
/// folder being edited.
///
/// <see cref="Build"/> is pure: the light and dark palettes are checked without
/// a desktop, and the registry read is the only part that can fail, falling back
/// to the Windows default blue on the shipped dark base.
/// </summary>
public static class SystemTheme
{
    public const string ThemeId = "system";
    public const string ThemeName = "System";

    /// <summary>Windows' own default accent, used when the registry has nothing.</summary>
    public const uint DefaultAccent = 0xFF0067C0;

    /// <summary>Builds the theme from the current Windows settings.</summary>
    public static ThemeDefinition Create()
    {
        var (accent, light) = Read();
        return new ThemeDefinition
        {
            Id = ThemeId,
            Name = ThemeName,
            Colors = ThemePalette.Resolve(Build(accent, light)),
            IsBuiltIn = true
        };
    }

    /// <summary>
    /// The Windows accent and app mode. Both are read-only lookups under the
    /// current user; any missing or unreadable value falls back to the default
    /// accent and a dark palette, which is what the player already looks like.
    /// </summary>
    public static (uint Accent, bool Light) Read()
    {
        var accent = DefaultAccent;
        var light = false;

        try
        {
            // ColorizationColor is 0xAARRGGBB, the same order SystemTheme uses.
            using var dwm = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (dwm?.GetValue("ColorizationColor") is int raw)
                accent = unchecked((uint)raw) | 0xFF000000;

            using var personalize = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (personalize?.GetValue("AppsUseLightTheme") is int mode)
                light = mode != 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            AppLog.Write($"theme: cannot read the Windows colours: {ex.Message}");
        }

        return (accent, light);
    }

    /// <summary>
    /// The authored tokens for one Windows accent and mode. Both palettes keep
    /// the player's structure - the video area stays dark in light mode, because
    /// a black picture box is not a theme - and differ in their greys and their
    /// text colours, exactly as Windows' own apps do.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Build(uint accent, bool light)
    {
        accent |= 0xFF000000;

        // Windows reports a near-grey when colour is disabled on the taskbar; an
        // accent with no chroma reads as a broken theme, so the default blue
        // answers instead of a palette of greys.
        if (Saturation(accent) <= 0.08)
            accent = DefaultAccent;

        uint white = 0xFFFFFFFF;
        uint black = 0xFF000000;

        var colors = light
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["background"] = "#F3F3F3",
                ["titleBar"] = "#F9F9F9",
                ["videoBackground"] = "#EDEDED",
                ["surface"] = "#FFFFFF",
                ["surfaceAlt"] = "#F7F7F7",
                ["surfaceRaised"] = "#FFFFFF",
                ["surfaceSunken"] = "#EFEFEF",
                ["control"] = "#E5E5E5",
                ["hover"] = "#DCDCDC",
                ["pressed"] = "#D0D0D0",
                ["border"] = "#C9C9C9",
                ["borderSoft"] = "#E0E0E0",
                ["text"] = "#1A1A1A",
                ["textMuted"] = "#5A5A5A",
                ["textDim"] = "#767676",
                ["success"] = "#0F7B0F",
                ["warning"] = "#9D5D00",
                ["danger"] = "#C42B1C",
                ["liveSurface"] = "#FCE4E6",
                ["watchSurface"] = "#E8E8E8"
            }
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["background"] = "#202020",
                ["titleBar"] = "#272727",
                ["videoBackground"] = "#000000",
                ["surface"] = "#2B2B2B",
                ["surfaceAlt"] = "#323232",
                ["surfaceRaised"] = "#3A3A3A",
                ["surfaceSunken"] = "#262626",
                ["control"] = "#333333",
                ["hover"] = "#3F3F3F",
                ["pressed"] = "#474747",
                ["border"] = "#454545",
                ["borderSoft"] = "#363636",
                ["text"] = "#FFFFFF",
                ["textMuted"] = "#B0B0B0",
                ["textDim"] = "#8A8A8A",
                ["success"] = "#6CCB5F",
                ["warning"] = "#FCE100",
                ["danger"] = "#FF99A4",
                ["liveSurface"] = "#3E2023",
                ["watchSurface"] = "#333333"
            };

        colors["accent"] = ThemePalette.HexString(accent);

        // The second accent (switch thumbs, selected chips, trim handles) has to
        // stay readable against the surface it sits on, so it is derived away
        // from the background rather than pinned to a fixed gold: lighter on the
        // dark palette, darker on the light one.
        var gold = light
            ? ThemePalette.Mix(accent, black, 0.45)
            : ThemePalette.Mix(accent, white, 0.55);
        colors["gold"] = ThemePalette.HexString(gold);

        return colors;
    }

    /// <summary>Chromishness of an opaque colour, 0-1: max minus min channel over
    /// max. Used to tell a real accent from Windows' desaturated "grey" report.</summary>
    private static double Saturation(uint argb)
    {
        var r = (byte)(argb >> 16) / 255.0;
        var g = (byte)(argb >> 8) / 255.0;
        var b = (byte)argb / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        return max <= 0.001 ? 0 : (max - min) / max;
    }
}
