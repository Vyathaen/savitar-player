using System.Text.Json;

namespace SavitarPlayer.Services;

/// <summary>
/// One theme as it was authored: an id, a name and the colours it overrides.
/// <see cref="Colors"/> is the resolved palette - the author's values layered
/// over the defaults, with every derived token filled in - so a brush can be
/// looked up for any token, never only the ones the file spelled out.
/// </summary>
public sealed class ThemeDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyDictionary<string, string> Colors { get; init; }
    public bool IsBuiltIn { get; init; }
    public ThemeLook Look { get; init; } = ThemeLook.Default;
    public string? Path { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>A resolved hex value; a missing token is a bug, so the default
    /// palette answers rather than the app turning invisible.</summary>
    public string Hex(string token)
        => Colors.TryGetValue(token, out var value)
            ? value
            : ThemePalette.Default.TryGetValue(token, out var fallback) ? fallback : "#FF000000";
}

/// <summary>
/// What a theme asks the shell to wear besides its colours: the name of a
/// shipped control look, an optional backdrop image and how far that image is
/// dimmed behind the interface.
///
/// The numbers of a look - control radii, the outline weight, the display face -
/// live in <see cref="LookCatalog"/> in code and a file can only name a look the
/// player already ships, so the old promise holds: a theme file still cannot
/// move, resize or break a control, it can only pick a shape the player made.
/// </summary>
public sealed class ThemeLook
{
    public static readonly ThemeLook Default = new();

    /// <summary>A shipped skin name: <c>default</c> or <c>grand</c>.</summary>
    public string Buttons { get; init; } = LookCatalog.DefaultName;

    /// <summary>A bare file name in the themes folder, or an asset the player
    /// ships; null when the theme wants no backdrop.</summary>
    public string? Backdrop { get; init; }

    /// <summary>0 leaves the image untouched, 1 makes it black.</summary>
    public double BackdropDim { get; init; } = 0.55;

    /// <summary>A shipped material the interface wears (see
    /// <see cref="MaterialCatalog"/>), or null for a flat palette.</summary>
    public string? Material { get; init; }

    /// <summary>True when the file named a material, so <c>"none"</c> can mean
    /// "no material" instead of "use the theme's own default".</summary>
    public bool MaterialSpecified { get; init; }

    /// <summary>How icons sit on that material: burn, draw, emboss or frost.</summary>
    public string? Icons { get; init; }

    public bool IconsSpecified { get; init; }

    public bool HasBackdrop => !string.IsNullOrWhiteSpace(Backdrop);

    public bool HasMaterial => !string.IsNullOrWhiteSpace(Material);
}

/// <summary>
/// The theme file format, kept free of WPF types so the checks can parse and
/// validate every shipped theme without a window.
///
/// The contract that keeps themes from breaking the layout: a theme file names
/// colours, a look and nothing else. Ids and names are text; <c>colors</c> maps a
/// token to a hex value; <c>look</c> names a shipped skin and a backdrop image
/// and carries no measurements. Any other member - a width, a radius, a margin -
/// is an error, because the dimensions live in the XAML and are the same for
/// every theme (<see cref="TryParse"/> rejects it rather than quietly ignoring it).
///
/// Tokens are semantic, not per-control: one <c>control</c> value paints every
/// switch track, segmented segment, menu chip and text box; <c>hover</c> paints
/// every hover, and so on. A theme normally sets the accent and a handful of
/// surfaces and inherits the rest.
/// </summary>
public static class ThemePalette
{
    public const string DefaultThemeId = "savitar";

    /// <summary>Every colour a theme may author, in the order the themes folder
    /// README lists them. Missing ones are inherited from the default theme.</summary>
    public static readonly IReadOnlyList<string> Tokens = new[]
    {
        "background", "titleBar", "videoBackground",
        "surface", "surfaceAlt", "surfaceRaised", "surfaceSunken",
        "control", "hover", "pressed",
        "border", "borderSoft",
        "text", "textMuted", "textDim",
        "accent", "gold",
        "success", "warning", "danger",
        "liveSurface", "watchSurface"
    };

    /// <summary>Tokens computed from the authored ones, so a theme never has to
    /// keep twenty near-identical tints in sync by hand.</summary>
    public static readonly IReadOnlyList<string> DerivedTokens = new[]
    {
        "tabFill", "tabEdge",
        "disabledText", "textFaint", "textOnAccent",
        "borderFaint", "borderStrong", "hairline",
        "windowHover", "selectedItem", "pill",
        "goldWash", "goldWashFaint", "accentWashFaint",
        "gradientStart", "gradientEnd",
        "gradientHoverStart", "gradientHoverEnd",
        "gradientPressedStart", "gradientPressedEnd"
    };

    /// <summary>The shipped Savitar palette. Also the base every theme inherits:
    /// a file that names only <c>accent</c> keeps all of these.</summary>
    public static readonly IReadOnlyDictionary<string, string> Default =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["background"] = "#0C0C0C",
            ["titleBar"] = "#101010",
            ["videoBackground"] = "#0F0F0F",
            ["surface"] = "#151515",
            ["surfaceAlt"] = "#1B1B1B",
            ["surfaceRaised"] = "#242424",
            ["surfaceSunken"] = "#181818",
            ["control"] = "#202020",
            ["hover"] = "#2C2C2C",
            ["pressed"] = "#313131",
            ["border"] = "#2B2B2B",
            ["borderSoft"] = "#202020",
            ["text"] = "#F5F5F5",
            ["textMuted"] = "#939393",
            ["textDim"] = "#666666",
            ["accent"] = "#6E3A8C",
            ["gold"] = "#E8C264",
            ["success"] = "#47D18C",
            ["warning"] = "#FFB454",
            ["danger"] = "#FF5C6C",
            ["liveSurface"] = "#3A1D23",
            ["watchSurface"] = "#292929"
        };

    public static bool IsToken(string key) => Tokens.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads one theme file. Failures leave <paramref name="theme"/> null and
    /// describe the problem in <paramref name="error"/>; the caller skips the
    /// file instead of taking the app down with it.
    /// </summary>
    public static bool TryParse(
        string json,
        string? path,
        bool builtIn,
        out ThemeDefinition? theme,
        out string error)
    {
        theme = null;
        error = string.Empty;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            error = $"not valid JSON: {ex.Message}";
            return false;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "the file must hold one JSON object";
                return false;
            }

            string? id = null;
            string? name = null;
            var authored = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var warnings = new List<string>();
            var lookButtons = LookCatalog.DefaultName;
            string? lookBackdrop = null;
            var lookDim = ThemeLook.Default.BackdropDim;
            string? lookMaterial = null;
            var materialSpecified = false;
            string? lookIcons = null;
            var iconsSpecified = false;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                switch (property.Name.ToLowerInvariant())
                {
                    case "id":
                        id = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                        break;
                    case "name":
                        name = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                        break;
                    case "colors":
                        if (property.Value.ValueKind != JsonValueKind.Object)
                        {
                            error = "\"colors\" must be an object of token: \"#RRGGBB\"";
                            return false;
                        }

                        foreach (var color in property.Value.EnumerateObject())
                        {
                            if (color.Value.ValueKind != JsonValueKind.String)
                            {
                                error = $"colour \"{color.Name}\" must be a hex string";
                                return false;
                            }

                            var hex = color.Value.GetString() ?? string.Empty;
                            if (!TryArgb(hex, out _))
                            {
                                error = $"colour \"{color.Name}\" is not a hex colour: {hex}";
                                return false;
                            }

                            if (!IsToken(color.Name))
                            {
                                // A typo must not be silently treated as a colour:
                                // it is reported and ignored, and the default stays.
                                warnings.Add($"unknown token \"{color.Name}\" ignored");
                                continue;
                            }

                            authored[color.Name.ToLowerInvariant()] = Normalize(hex);
                        }

                        break;
                    case "look":
                        if (property.Value.ValueKind != JsonValueKind.Object)
                        {
                            error = "\"look\" must be an object";
                            return false;
                        }

                        foreach (var member in property.Value.EnumerateObject())
                        {
                            switch (member.Name.ToLowerInvariant())
                            {
                                case "buttons":
                                    var skin = member.Value.ValueKind == JsonValueKind.String
                                        ? (member.Value.GetString() ?? string.Empty).Trim()
                                        : string.Empty;
                                    if (skin.Length is 0 or > 24 ||
                                        !skin.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
                                    {
                                        error = "\"look.buttons\" must be lowercase letters, digits or '-' (at most 24)";
                                        return false;
                                    }

                                    lookButtons = skin;
                                    break;

                                case "backdrop":
                                    var file = member.Value.ValueKind == JsonValueKind.String
                                        ? (member.Value.GetString() ?? string.Empty).Trim()
                                        : string.Empty;
                                    // A bare name only: a theme must not be able to
                                    // point the player at a path elsewhere on disk.
                                    if (file.Length is 0 or > 120 || file.Contains('/') ||
                                        file.Contains('\\') || file.Contains("..", StringComparison.Ordinal))
                                    {
                                        error = "\"look.backdrop\" must be a plain file name in the themes folder";
                                        return false;
                                    }

                                    lookBackdrop = file;
                                    break;

                                case "material":
                                    var surface = member.Value.ValueKind == JsonValueKind.String
                                        ? (member.Value.GetString() ?? string.Empty).Trim()
                                        : string.Empty;
                                    // Shape only, like a look's name: the shipped list
                                    // is resolved in code, so a file can pick a
                                    // material but never bring one.
                                    if (surface.Length is > 16 ||
                                        (surface.Length > 0 &&
                                         !surface.All(c => char.IsAsciiLetterLower(c) || c == '-')))
                                    {
                                        error = "\"look.material\" must be a lowercase material name";
                                        return false;
                                    }

                                    lookMaterial = surface;
                                    materialSpecified = true;
                                    break;

                                case "icons":
                                    var treatment = member.Value.ValueKind == JsonValueKind.String
                                        ? (member.Value.GetString() ?? string.Empty).Trim()
                                        : string.Empty;
                                    if (treatment.Length is > 12 ||
                                        (treatment.Length > 0 &&
                                         !treatment.All(c => char.IsAsciiLetterLower(c) || c == '-')))
                                    {
                                        error = "\"look.icons\" must be a lowercase treatment name";
                                        return false;
                                    }

                                    lookIcons = treatment;
                                    iconsSpecified = true;
                                    break;

                                case "backdropdim":
                                    if (member.Value.ValueKind != JsonValueKind.Number ||
                                        !member.Value.TryGetDouble(out var dim) || dim is < 0 or > 1)
                                    {
                                        error = "\"look.backdropDim\" must be a number from 0 to 1";
                                        return false;
                                    }

                                    lookDim = dim;
                                    break;

                                default:
                                    error = $"\"look.{member.Name}\" is not a look field (" +
                                            "a look names a shipped skin and a backdrop; sizes stay fixed)";
                                    return false;
                            }
                        }

                        break;

                    default:
                        // Dimensions are not part of a theme, and neither is
                        // anything else: the file must not be able to move a card.
                        error = $"\"{property.Name}\" is not a theme field (themes hold colours and a look; sizes stay fixed)";
                        return false;
                }
            }

            if (string.IsNullOrWhiteSpace(id) || id.Length > 32 ||
                !id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            {
                error = "\"id\" must be lowercase letters, digits or '-' (at most 32)";
                return false;
            }

            if (string.IsNullOrWhiteSpace(name) || name.Length > 40)
            {
                error = "\"name\" must be 1-40 characters";
                return false;
            }

            theme = new ThemeDefinition
            {
                Id = id,
                Name = name.Trim(),
                Colors = Resolve(authored),
                Look = new ThemeLook
                {
                    Buttons = lookButtons,
                    Backdrop = lookBackdrop,
                    BackdropDim = lookDim,
                    Material = lookMaterial,
                    MaterialSpecified = materialSpecified,
                    Icons = lookIcons,
                    IconsSpecified = iconsSpecified
                },
                IsBuiltIn = builtIn,
                Path = path,
                Warnings = warnings
            };
            return true;
        }
    }

    /// <summary>Layers the authored colours over the defaults and computes every
    /// derived token, so callers only ever look tokens up.</summary>
    public static IReadOnlyDictionary<string, string> Resolve(IReadOnlyDictionary<string, string> authored)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (token, hex) in Default)
            merged[token] = hex;
        foreach (var (token, hex) in authored)
        {
            if (IsToken(token))
                merged[token.ToLowerInvariant()] = Normalize(hex);
        }

        TryArgb(merged["background"], out var background);
        TryArgb(merged["surfaceAlt"], out var surfaceAlt);
        TryArgb(merged["surfaceRaised"], out var surfaceRaised);
        TryArgb(merged["border"], out var border);
        TryArgb(merged["text"], out var text);
        TryArgb(merged["textMuted"], out var textMuted);
        TryArgb(merged["accent"], out var accent);
        TryArgb(merged["gold"], out var gold);

        void Set(string token, uint value) => merged[token] = HexString(value);

        Set("tabFill", Mix(accent, background, 0.28));
        Set("tabEdge", accent);
        Set("disabledText", WithAlpha(textMuted, 0x59));
        Set("textFaint", WithAlpha(text, 0x73));
        Set("textOnAccent", 0x99FFFFFF);
        Set("borderFaint", WithAlpha(border, 0x73));
        Set("borderStrong", Mix(border, text, 0.12));
        Set("hairline", WithAlpha(border, 0x33));
        Set("windowHover", Mix(surfaceAlt, text, 0.02));
        Set("selectedItem", Mix(surfaceRaised, text, 0.05));
        Set("pill", WithAlpha(surfaceRaised, 0xF2));
        Set("goldWash", WithAlpha(gold, 0x4D));
        Set("goldWashFaint", WithAlpha(gold, 0x22));
        Set("accentWashFaint", WithAlpha(accent, 0x2E));
        Set("gradientStart", background);
        Set("gradientEnd", accent);
        Set("gradientHoverStart", WithAlpha(background, 0xE0));
        Set("gradientHoverEnd", WithAlpha(Mix(accent, 0xFFFFFFFF, 0.30), 0xE0));
        Set("gradientPressedStart", WithAlpha(background, 0xB8));
        Set("gradientPressedEnd", WithAlpha(accent, 0xB8));

        return merged;
    }

    /// <summary>#RGB, #ARGB, #RRGGBB or #AARRGGBB to 0xAARRGGBB.</summary>
    public static bool TryArgb(string hex, out uint argb)
    {
        argb = 0xFF000000;
        if (string.IsNullOrWhiteSpace(hex))
            return false;

        var text = hex.Trim();
        if (text.StartsWith('#'))
            text = text[1..];
        if (text.Length is not (3 or 4 or 6 or 8) || !text.All(Uri.IsHexDigit))
            return false;

        static byte Pair(string value) => Convert.ToByte(value, 16);

        if (text.Length <= 4)
            text = string.Concat(text.Select(c => new string(c, 2)));

        var offset = text.Length == 8 ? 2 : 0;
        var a = text.Length == 8 ? Pair(text[..2]) : (byte)0xFF;
        var r = Pair(text.Substring(offset, 2));
        var g = Pair(text.Substring(offset + 2, 2));
        var b = Pair(text.Substring(offset + 4, 2));
        argb = (uint)(a << 24 | r << 16 | g << 8 | b);
        return true;
    }

    /// <summary>The shortest form that keeps the alpha: #RRGGBB when opaque.</summary>
    public static string HexString(uint argb)
    {
        var a = (byte)(argb >> 24);
        var r = (byte)(argb >> 16);
        var g = (byte)(argb >> 8);
        var b = (byte)argb;
        return a == 0xFF ? $"#{r:X2}{g:X2}{b:X2}" : $"#{a:X2}{r:X2}{g:X2}{b:X2}";
    }

    private static string Normalize(string hex)
    {
        return TryArgb(hex, out var argb) ? HexString(argb) : hex;
    }

    /// <summary>Byte-wise blend of two opaque colours; <paramref name="t"/> 0 is
    /// <paramref name="from"/>, 1 is <paramref name="to"/>. Alpha comes from
    /// <paramref name="from"/>, so mixing an opaque pair stays opaque.</summary>
    public static uint Mix(uint from, uint to, double t)
    {
        t = Math.Clamp(t, 0, 1);
        byte Channel(int shift)
        {
            var a = (byte)(from >> shift);
            var b = (byte)(to >> shift);
            return (byte)Math.Round(a + (b - a) * t);
        }

        return (from & 0xFF000000) | (uint)(Channel(16) << 16 | Channel(8) << 8 | Channel(0));
    }

    public static uint WithAlpha(uint color, byte alpha) => (color & 0x00FFFFFF) | (uint)(alpha << 24);
}
