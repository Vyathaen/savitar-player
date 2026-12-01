using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace SavitarPlayer.Services;

/// <summary>
/// The app's colour layer. Every brush the interface names - the palette, the
/// control states and the tints derived from the accent - is written here at
/// startup, and rewritten in place when another theme is picked, because the
/// XAML refers to them as <see cref="DynamicResourceExtension"/> lookups.
///
/// Themes are files: the built-in ones ship inside the executable and are copied
/// into %LOCALAPPDATA%\SavitarPlayer\themes on first run as editable templates.
/// A file added there appears in the Themes menu the next time it is opened, and
/// one with a built-in's id replaces it. Only colours are read; the dimensions
/// belong to the XAML, so a theme cannot move, resize or break a control
/// (<see cref="ThemePalette.TryParse"/> enforces that).
/// </summary>
public static class ThemeService
{
    public const string FolderName = "themes";

    /// <summary>Author token to the brush resource the XAML looks up. One value
    /// therefore paints every control that uses that token, which is the point:
    /// twenty switches read <c>control</c>, not twenty theme entries.</summary>
    private static readonly (string Token, string Key)[] BrushMap =
    {
        ("background", "AppBackgroundBrush"),
        ("titleBar", "TitleBarBrush"),
        ("videoBackground", "VideoBackgroundBrush"),
        ("surface", "SurfaceBrush"),
        ("surfaceAlt", "Surface2Brush"),
        ("surfaceRaised", "Surface3Brush"),
        ("surfaceSunken", "SurfaceSunkenBrush"),
        ("control", "ControlBrush"),
        ("hover", "HoverBrush"),
        ("pressed", "PressedBrush"),
        ("border", "BorderBrush"),
        ("borderSoft", "BorderSoftBrush"),
        ("text", "TextBrush"),
        ("textMuted", "TextMutedBrush"),
        ("textDim", "TextDimBrush"),
        ("accent", "AccentBrush"),
        ("gold", "Accent2Brush"),
        ("success", "SuccessBrush"),
        ("warning", "WarningBrush"),
        ("danger", "DangerBrush"),
        ("liveSurface", "LiveSurfaceBrush"),
        ("watchSurface", "WatchSurfaceBrush"),
        ("tabFill", "TabFillBrush"),
        ("tabEdge", "TabEdgeBrush"),
        ("disabledText", "DisabledTextBrush"),
        ("textFaint", "TextFaintBrush"),
        ("textOnAccent", "TextOnAccentBrush"),
        ("borderFaint", "BorderFaintBrush"),
        ("borderStrong", "BorderStrongBrush"),
        ("hairline", "HairlineBrush"),
        ("windowHover", "WindowHoverBrush"),
        ("selectedItem", "SelectedItemBrush"),
        ("pill", "PillBrush"),
        ("goldWash", "GoldWashBrush"),
        ("goldWashFaint", "GoldWashFaintBrush"),
        ("accentWashFaint", "AccentWashFaintBrush")
    };

    private static readonly List<ThemeDefinition> Loaded = new();

    public static string Folder => System.IO.Path.Combine(AppPaths.Folder, FolderName);

    public static IReadOnlyList<ThemeDefinition> Themes => Loaded;

    public static ThemeDefinition Current { get; private set; } = Fallback();

    /// <summary>Raised after the brushes have been replaced, so a control whose
    /// colours are local values (a cached brush, a painted tab) can refresh.</summary>
    public static event EventHandler? Changed;

    /// <summary>Loads the themes and installs the saved one. Called before the
    /// main window is built, so the first layout already has the right colours;
    /// an unknown or broken choice falls back to the default theme.</summary>
    public static void Initialize(string? savedId)
    {
        Reload();
        if (!Apply(savedId))
            Apply(ThemePalette.DefaultThemeId);
    }

    /// <summary>Rescans the themes folder. Built-in themes answer first, then the
    /// files, so a user file with a built-in id replaces it; a broken file is
    /// logged and skipped. The current selection is kept if it still exists.</summary>
    public static void Reload()
    {
        var found = new Dictionary<string, ThemeDefinition>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var (id, json) in EmbeddedThemes())
        {
            if (!ThemePalette.TryParse(json, null, builtIn: true, out var theme, out var error) || theme is null)
            {
                AppLog.Write($"theme: built-in {id} is invalid: {error}");
                continue;
            }

            if (found.TryAdd(theme.Id, theme))
                order.Add(theme.Id);
        }

        // System is generated, not shipped: its palette is read from Windows, so
        // it is added here for the card list and re-read when it is picked. A
        // file with the same id still wins, like any other built-in.
        var system = SystemTheme.Create();
        if (found.TryAdd(system.Id, system))
            order.Add(system.Id);

        EnsureFolder();

        try
        {
            foreach (var path in Directory.EnumerateFiles(Folder, "*.json").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string json;
                try
                {
                    json = File.ReadAllText(path);
                }
                catch (IOException ex)
                {
                    AppLog.Write($"theme: cannot read {System.IO.Path.GetFileName(path)}: {ex.Message}");
                    continue;
                }

                if (!ThemePalette.TryParse(json, path, builtIn: false, out var theme, out var error) || theme is null)
                {
                    AppLog.Write($"theme: skipping {System.IO.Path.GetFileName(path)}: {error}");
                    continue;
                }

                foreach (var warning in theme.Warnings)
                    AppLog.Write($"theme: {System.IO.Path.GetFileName(path)}: {warning}");

                if (!found.ContainsKey(theme.Id))
                    order.Add(theme.Id);
                found[theme.Id] = theme;
            }
        }
        catch (DirectoryNotFoundException)
        {
            // EnsureFolder created it; a race is not a reason to fail startup.
        }
        catch (IOException ex)
        {
            AppLog.Write($"theme: cannot list the themes folder: {ex.Message}");
        }

        if (found.Count == 0)
        {
            var fallback = Fallback();
            found[fallback.Id] = fallback;
            order.Add(fallback.Id);
        }

        Loaded.Clear();
        Loaded.AddRange(order
            .Where(found.ContainsKey)
            .Select(id => found[id])
            .OrderBy(theme => theme.Id.Equals(ThemePalette.DefaultThemeId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(theme => theme.Name, StringComparer.CurrentCultureIgnoreCase));
    }

    /// <summary>A theme that changed its id keeps working: a saved choice under
    /// the old id resolves to the new one, and the app-written file with the old
    /// name is moved to backup\ so the Appearance window lists the theme once.
    /// gtavi became grand on 2026-11-29, before either shipped.</summary>
    private static readonly Dictionary<string, string> RenamedIds =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["gtavi"] = "grand"
        };

    /// <summary>Installs a theme by id. Returns false for an unknown id - the
    /// caller keeps what is on screen instead of falling into a blank palette.</summary>
    public static bool Apply(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        if (RenamedIds.TryGetValue(id.Trim(), out var renamed))
            id = renamed;

        ThemeDefinition? theme;
        if (id.Trim().Equals(SystemTheme.ThemeId, StringComparison.OrdinalIgnoreCase))
        {
            // Read Windows again on every apply: a changed accent or a switch to
            // light apps shows the moment the System card is picked, without a
            // player restart.
            theme = SystemTheme.Create();
            var index = Loaded.FindIndex(t => t.Id.Equals(theme.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                Loaded[index] = theme;
            else
                Loaded.Insert(0, theme);
        }
        else
        {
            theme = Loaded.FirstOrDefault(t => t.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (theme is null)
            return false;

        Install(theme);
        Current = theme;
        Changed?.Invoke(null, EventArgs.Empty);
        return true;
    }

    public static Color Color(string token) => ColorOf(Current, token);

    public static Color ColorOf(ThemeDefinition theme, string token)
    {
        ThemePalette.TryArgb(theme.Hex(token), out var argb);
        return System.Windows.Media.Color.FromArgb(
            (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }

    public static Brush Brush(string token)
    {
        var brush = new SolidColorBrush(Color(token));
        brush.Freeze();
        return brush;
    }

    private static void Install(ThemeDefinition theme)
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
            return;

        SolidColorBrush Solid(string token)
        {
            var brush = new SolidColorBrush(ColorOf(theme, token));
            brush.Freeze();
            return brush;
        }

        LinearGradientBrush Gradient(string start, string end)
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            brush.GradientStops.Add(new GradientStop(ColorOf(theme, start), 0));
            brush.GradientStops.Add(new GradientStop(ColorOf(theme, end), 1));
            brush.Freeze();
            return brush;
        }

        // Every brush the interface names, with the two text greys lifted to a
        // contrast floor first: a theme that ships textDim at #666666 on a #202020
        // card is 2.4:1, which is what the sidebar's secondary lines looked like -
        // black text in a dark card (0.60.81). The floor is measured against the
        // theme's own card surface, so a light theme keeps its greys.
        var page = ColorOf(theme, "surface");
        foreach (var (token, key) in BrushMap)
        {
            var colour = ColorOf(theme, token);
            colour = key switch
            {
                "TextDimBrush" or "TextFaintBrush" => Lift(colour, page, 4.0),
                "TextMutedBrush" => Lift(colour, page, 4.6),
                // Composited before it is lifted: the token ships at 35 % alpha, so
                // a contrast ratio measured on its opaque RGB was never what the
                // screen showed - 35 % of #939393 on a #242424 box is #4A4A4A, which
                // read as black disabled text (2026-11-28).
                "DisabledTextBrush" => Lift(Over(colour, page), page, 3.0),
                _ => colour
            };

            var brush = new SolidColorBrush(colour);
            brush.Freeze();
            resources[key] = brush;
        }

        // Glyphs follow the muted text until a material re-cuts them; the styles
        // that draw an icon read this one brush (see InstallMaterial).
        resources["GlyphBrush"] = resources["TextMutedBrush"];

        // The mark's gradient and its two states are built from the accent, so a
        // theme that only changes the accent recolours every accent button too.
        resources["AccentGradientBrush"] = Gradient("gradientStart", "gradientEnd");
        resources["AccentGradientHoverBrush"] = Gradient("gradientHoverStart", "gradientHoverEnd");
        resources["AccentGradientPressedBrush"] = Gradient("gradientPressedStart", "gradientPressedEnd");

        InstallLook(theme);
    }

    /// <summary>WCAG relative luminance of a colour, alpha ignored.</summary>
    private static double Luminance(System.Windows.Media.Color colour)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(colour.R) + 0.7152 * Channel(colour.G) + 0.0722 * Channel(colour.B);
    }

    /// <summary>Contrast ratio between two colours, 1 to 21.</summary>
    private static double Contrast(System.Windows.Media.Color a, System.Windows.Media.Color b)
    {
        var one = Luminance(a);
        var two = Luminance(b);
        var lighter = Math.Max(one, two);
        var darker = Math.Min(one, two);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>
    /// A translucent token over <paramref name="background"/>, as the screen would
    /// blend it, opaque. A brush's contrast has to be measured on what is drawn.
    /// </summary>
    private static System.Windows.Media.Color Over(
        System.Windows.Media.Color colour, System.Windows.Media.Color background)
    {
        var alpha = colour.A / 255.0;
        return System.Windows.Media.Color.FromArgb(
            255,
            (byte)Math.Round(colour.R * alpha + background.R * (1 - alpha)),
            (byte)Math.Round(colour.G * alpha + background.G * (1 - alpha)),
            (byte)Math.Round(colour.B * alpha + background.B * (1 - alpha)));
    }

    /// <summary>
    /// The colour moved toward white until it reads against <paramref name="background"/>.
    /// Mixed rather than clamped, so a tinted grey keeps its hue instead of going
    /// flat; a colour that already clears the target is returned as it is.
    /// </summary>
    private static System.Windows.Media.Color Lift(
        System.Windows.Media.Color colour, System.Windows.Media.Color background, double target)
    {
        if (Contrast(colour, background) >= target)
            return colour;

        for (var step = 1; step <= 20; step++)
        {
            var amount = step / 20.0;
            var lifted = System.Windows.Media.Color.FromArgb(
                colour.A,
                (byte)Math.Round(colour.R + (255 - colour.R) * amount),
                (byte)Math.Round(colour.G + (255 - colour.G) * amount),
                (byte)Math.Round(colour.B + (255 - colour.B) * amount));

            if (Contrast(lifted, background) >= target)
                return lifted;
        }

        return System.Windows.Media.Color.FromArgb(colour.A, 255, 255, 255);
    }

    /// <summary>
    /// Installs the shape a theme's <c>look</c> names: the corner radii, the
    /// outline weight, the display face and the backdrop image with the scrim
    /// that dims it. Every one is a resource the templates read through
    /// <c>DynamicResource</c>, so picking another card repaints the open window
    /// instead of needing a restart.
    ///
    /// The values come from <see cref="LookCatalog"/>, never from the file - a
    /// theme names a shipped skin. The backdrop follows the same rule: a bare
    /// file name resolved inside the themes folder first, then in the assets the
    /// player ships, so a user can replace the art by dropping a file beside the
    /// theme.
    /// </summary>
    private static void InstallLook(ThemeDefinition theme)
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
            return;

        var skin = LookCatalog.Resolve(theme.Look.Buttons);
        resources["ThemeCornerControl"] = new CornerRadius(skin.ControlRadius);
        resources["ThemeCornerCard"] = new CornerRadius(skin.CardRadius);
        resources["ThemeCornerBadge"] = new CornerRadius(skin.BadgeRadius);
        resources["ThemeOutline"] = new Thickness(skin.Outline);
        resources["ThemeDisplayFont"] = new FontFamily(skin.DisplayFont);

        var backdrop = LoadBackdrop(theme.Look.Backdrop);
        resources["ThemeBackdropSource"] = backdrop;

        // The scrim is a flat colour, never a gradient: a full-window ramp is
        // exactly the thing WPF bands (see the idle screen's note in 0.60.56).
        // With no backdrop it is fully transparent, so a theme without art keeps
        // the idle screen it had.
        var scrim = new SolidColorBrush(backdrop is null
            ? Colors.Transparent
            : ColorOf(theme, "background") with
            {
                A = (byte)Math.Round(Math.Clamp(theme.Look.BackdropDim, 0, 0.95) * 255)
            });
        scrim.Freeze();
        resources["ThemeBackdropScrimBrush"] = scrim;
        resources["ThemeLookName"] = skin.Name;

        // A glass theme keeps the theme file's own translucent colours. The
        // gradient panes, the condensation tile and the engraved lettering that
        // 0.60.81 added to this look are gone (2026-11-29): a filter over the
        // snapshot read as fog, not as glass.
        // The one trait the shell acts on itself: a glass look asks Windows for
        // its acrylic backdrop (0.60.79).
        resources["ThemeGlass"] = skin.Glass;

        InstallMaterial(resources, theme);
    }

    /// <summary>
    /// The material under the interface. A theme names one of the shipped
    /// surfaces (see <see cref="MaterialTexture"/> - wood, sand, snow, leaves,
    /// spring, carbon, metal, anime) and the shell generates its tile, lays it
    /// behind every row, opens the surface brushes so the grain shows through the
    /// cards, and cuts the icons the way that material takes a mark: charred into
    /// wood, inked into sand, embossed on metal, lit on snow.
    ///
    /// A theme that names nothing gets the material its id implies, so a user's
    /// old copy of winter.json keeps working; a file that says
    /// <c>"material": "none"</c> gets a flat palette instead.
    /// </summary>
    private static void InstallMaterial(ResourceDictionary resources, ThemeDefinition theme)
    {
        var material = theme.Look.MaterialSpecified
            ? MaterialCatalog.Normalize(theme.Look.Material)
            : MaterialCatalog.Normalize(MaterialCatalog.ForTheme(theme.Id));

        var treatment = MaterialCatalog.NormalizeTreatment(
            theme.Look.IconsSpecified ? theme.Look.Icons : MaterialCatalog.IconsForTheme(theme.Id));

        resources["GlyphBrush"] = resources["TextMutedBrush"];
        resources.Remove("GlyphEffect");
        resources.Remove("ThemeMaterialBrush");

        if (material is null)
            return;

        var tile = MaterialTexture.Create(material);
        if (tile is null)
        {
            AppLog.Write($"theme: material \"{material}\" could not be generated");
            return;
        }

        // One tile per 512 px, laid from the window's top left: the texture is a
        // surface, not a backdrop image, so it must not stretch with the window.
        var brush = new ImageBrush(tile)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, MaterialTexture.TileSize, MaterialTexture.TileSize),
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top
        };
        brush.Freeze();
        resources["ThemeMaterialBrush"] = brush;

        OpenSurfaces(resources);
        InstallGlyphs(resources, treatment, theme);

        AppLog.Write($"theme: material {material}, icons {treatment}");
    }

    /// <summary>
    /// Re-cuts the surface brushes with alpha so the material reads through them.
    /// The bars keep more of their own colour than a panel does (lettering sits on
    /// both), the window's own background goes fully clear because the material
    /// tile is drawn there, and every card keeps enough of the theme's surface to
    /// hold light text.
    /// </summary>
    private static void OpenSurfaces(ResourceDictionary resources)
    {
        (string Key, double Alpha)[] open =
        {
            ("AppBackgroundBrush", 0.0),
            ("TitleBarBrush", MaterialCatalog.BarAlpha),
            // The video surface paints the idle screen, the controls bar and the
            // fullscreen bars as well as the box the picture lands in, so opening
            // it is what carries the material down the window instead of leaving
            // it as a strip behind the title bar.
            ("VideoBackgroundBrush", MaterialCatalog.VideoAlpha),
            ("SurfaceBrush", MaterialCatalog.PanelAlpha),
            ("Surface2Brush", MaterialCatalog.PanelAlpha + 0.06),
            ("Surface3Brush", MaterialCatalog.PanelAlpha + 0.14),
            ("SurfaceSunkenBrush", MaterialCatalog.PanelAlpha + 0.16),
            ("ControlBrush", MaterialCatalog.PanelAlpha + 0.02),
            ("HoverBrush", MaterialCatalog.PanelAlpha + 0.16),
            ("PressedBrush", MaterialCatalog.PanelAlpha + 0.20)
        };

        foreach (var (key, alpha) in open)
        {
            if (resources[key] is Brush brush)
                resources[key] = Fade(brush, alpha);
        }
    }

    /// <summary>The same brush with its alpha scaled, a gradient included, so a
    /// glass look's panes and a flat theme's fills both open the same way.</summary>
    private static Brush Fade(Brush brush, double alpha)
    {
        static byte A(byte current, double scale) => (byte)Math.Clamp(current * scale, 0, 255);

        switch (brush)
        {
            case SolidColorBrush solid:
                var faded = new SolidColorBrush(System.Windows.Media.Color.FromArgb(
                    A(solid.Color.A, alpha), solid.Color.R, solid.Color.G, solid.Color.B));
                faded.Freeze();
                return faded;

            case LinearGradientBrush gradient:
                var copy = new LinearGradientBrush
                {
                    StartPoint = gradient.StartPoint,
                    EndPoint = gradient.EndPoint,
                    MappingMode = gradient.MappingMode,
                    SpreadMethod = gradient.SpreadMethod
                };
                foreach (var stop in gradient.GradientStops)
                {
                    copy.GradientStops.Add(new GradientStop(
                        System.Windows.Media.Color.FromArgb(A(stop.Color.A, alpha), stop.Color.R, stop.Color.G, stop.Color.B),
                        stop.Offset));
                }

                copy.Freeze();
                return copy;

            default:
                return brush;
        }
    }

    /// <summary>
    /// How a glyph sits on the material. The brush is the ink, the effect is what
    /// makes it a mark rather than a shape: <c>burn</c> is a near-black glyph with
    /// an ember rim, <c>draw</c> an inked one with a soft edge, <c>emboss</c> a
    /// hard one-pixel shadow, <c>frost</c> the lit lower edge the glass look uses.
    /// </summary>
    private static void InstallGlyphs(ResourceDictionary resources, string treatment, ThemeDefinition theme)
    {
        if (treatment == "none")
            return;

        var baseColour = ColorOf(theme, "textMuted");
        Brush glyph = resources["TextMutedBrush"] as Brush ?? Brushes.Gray;
        Effect? effect;

        switch (treatment)
        {
            case "burn":
                // Charred: darker than the wood it sits in, with the warm rim heat
                // leaves around a burn.
                glyph = Solid(Shade(baseColour, 0.18, 1));
                effect = new DropShadowEffect
                {
                    Color = System.Windows.Media.Color.FromRgb(0xFF, 0x8A, 0x3A),
                    ShadowDepth = 0,
                    BlurRadius = 4.5,
                    Opacity = 0.42,
                    RenderingBias = RenderingBias.Performance
                };
                break;

            case "draw":
                // Inked into sand: a dark mark whose edge has bled a little.
                glyph = Solid(Shade(baseColour, 0.30, 1));
                effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    ShadowDepth = 0,
                    BlurRadius = 2.6,
                    Opacity = 0.55,
                    RenderingBias = RenderingBias.Performance
                };
                break;

            case "emboss":
                // Raised off metal: the palette's own light grey, with a hard
                // shadow one pixel down so it stands out of the sheet.
                effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    Direction = 270,
                    ShadowDepth = 1.4,
                    BlurRadius = 0.6,
                    Opacity = 0.85,
                    RenderingBias = RenderingBias.Performance
                };
                break;

            case "frost":
                // The glass look's lit lower edge, reused for snow.
                effect = new DropShadowEffect
                {
                    Color = Colors.White,
                    Direction = 270,
                    ShadowDepth = 1,
                    BlurRadius = 0.3,
                    Opacity = 0.7,
                    RenderingBias = RenderingBias.Performance
                };
                break;

            default:
                return;
        }

        effect.Freeze();
        resources["GlyphBrush"] = glyph;
        resources["GlyphEffect"] = effect;
    }

    private static SolidColorBrush Solid(System.Windows.Media.Color colour)
    {
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        return brush;
    }

    /// <summary>The same colour, its brightness moved by <paramref name="light"/>
    /// and its alpha by <paramref name="alpha"/>.</summary>
    private static System.Windows.Media.Color Shade(
        System.Windows.Media.Color colour, double light, double alpha) => System.Windows.Media.Color.FromArgb(
        (byte)Math.Round(Math.Clamp(colour.A * alpha, 0, 255)),
        (byte)Math.Round(Math.Clamp(colour.R * light, 0, 255)),
        (byte)Math.Round(Math.Clamp(colour.G * light, 0, 255)),
        (byte)Math.Round(Math.Clamp(colour.B * light, 0, 255)));

    /// <summary>The theme's backdrop image, or null. The themes folder wins over
    /// the shipped copy so the art stays replaceable; a name that resolves to
    /// neither is logged and leaves the idle screen plain.</summary>
    private static ImageSource? LoadBackdrop(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        try
        {
            var local = System.IO.Path.Combine(Folder, name);
            if (File.Exists(local))
                return Decode(System.IO.File.ReadAllBytes(local));

            var assembly = typeof(ThemeService).Assembly;
            var resource = assembly.GetManifestResourceNames().FirstOrDefault(candidate =>
                candidate.Equals(EmbeddedAssetsPrefix + name, StringComparison.OrdinalIgnoreCase));
            if (resource is null)
            {
                AppLog.Write($"theme: backdrop {name} is in neither the themes folder nor the app");
                return null;
            }

            using var stream = assembly.GetManifestResourceStream(resource);
            if (stream is null)
                return null;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return Decode(buffer.ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AppLog.Write($"theme: backdrop {name} cannot be read: {ex.Message}");
            return null;
        }

        static BitmapImage Decode(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
    }

    private const string EmbeddedAssetsPrefix = "SavitarPlayer.Themes.Assets.";

    /// <summary>Writes the built-in templates, the shipped art and a README into
    /// the themes folder. A file that is already there is the user's, so it is left
    /// alone - except on an app upgrade, when a shipped file is refreshed from the
    /// assembly and the copy that was there moves to backup\ first. Without that,
    /// a palette or a look could never reach anyone who has run the player before:
    /// their folder copy shadows the assembly for every load.</summary>
    private static void EnsureFolder()
    {
        try
        {
            Directory.CreateDirectory(Folder);

            var upgrading = StampIsStale();
            foreach (var (id, json) in EmbeddedThemes())
            {
                var path = System.IO.Path.Combine(Folder, id + ".json");
                if (!File.Exists(path))
                {
                    File.WriteAllText(path, json, new UTF8Encoding(false));
                    continue;
                }

                if (upgrading)
                    Refresh(path, id + ".json", json);
            }

            // A renamed theme: the old file is in the way of its replacement (the
            // Appearance window would list both), so it goes where a refreshed
            // copy goes. Only once the new file is there, so a rename that has
            // not arrived cannot take a theme with it.
            foreach (var (oldId, newId) in RenamedIds)
            {
                var stale = System.IO.Path.Combine(Folder, oldId + ".json");
                var replacement = System.IO.Path.Combine(Folder, newId + ".json");
                if (!File.Exists(stale) || !File.Exists(replacement))
                    continue;

                try
                {
                    Directory.CreateDirectory(BackupFolder);
                    var kept = System.IO.Path.Combine(BackupFolder, oldId + ".json");
                    if (File.Exists(kept))
                        File.Delete(kept);
                    File.Move(stale, kept);
                    AppLog.Write(
                        $"theme: {oldId}.json is {newId}.json now - the old copy is in backup");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Write($"theme: cannot retire {oldId}.json: {ex.Message}");
                }
            }

            // The shipped art, so the artwork a theme points at can be replaced
            // by dropping a file of the same name beside it.
            var assembly = typeof(ThemeService).Assembly;
            foreach (var resource in assembly.GetManifestResourceNames()
                         .Where(name => name.StartsWith(EmbeddedAssetsPrefix, StringComparison.Ordinal)))
            {
                var path = System.IO.Path.Combine(Folder, resource[EmbeddedAssetsPrefix.Length..]);
                if (File.Exists(path))
                    continue;

                using var stream = assembly.GetManifestResourceStream(resource);
                if (stream is null)
                    continue;
                using var file = File.Create(path);
                stream.CopyTo(file);
            }

            var readme = System.IO.Path.Combine(Folder, "README.txt");
            if (!File.Exists(readme))
                File.WriteAllText(readme, Readme, new UTF8Encoding(false));
            else if (upgrading)
                Refresh(readme, "README.txt", Readme);

            // The stamp is what makes the refresh run once per version rather than
            // on every start; losing it only costs a redundant comparison.
            File.WriteAllText(StampPath, CurrentVersion, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"theme: cannot prepare the themes folder: {ex.Message}");
        }
    }

    private static string StampPath => System.IO.Path.Combine(Folder, ".version");

    private static string BackupFolder => System.IO.Path.Combine(Folder, "backup");

    private static string CurrentVersion =>
        typeof(ThemeService).Assembly.GetName().Version?.ToString(3) ?? "0";

    private static bool StampIsStale()
    {
        try
        {
            return !File.Exists(StampPath) || File.ReadAllText(StampPath).Trim() != CurrentVersion;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Replaces an app-written file with the shipped text, keeping the
    /// previous copy in backup\ so an edit to a shipped theme is never lost. A file
    /// that already matches, or that cannot be read or backed up, is left alone.</summary>
    private static void Refresh(string path, string name, string shipped)
    {
        try
        {
            var existing = File.ReadAllText(path);
            if (existing == shipped)
                return;

            Directory.CreateDirectory(BackupFolder);
            File.Copy(path, System.IO.Path.Combine(BackupFolder, name), overwrite: true);
            File.WriteAllText(path, shipped, new UTF8Encoding(false));
            AppLog.Write($"theme: {name} refreshed from the shipped copy (the previous one is in backup)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"theme: keeping {name}: {ex.Message}");
        }
    }

    private static IEnumerable<(string Id, string Json)> EmbeddedThemes()
    {
        const string Prefix = "SavitarPlayer.Themes.";
        var assembly = typeof(ThemeService).Assembly;
        foreach (var name in assembly.GetManifestResourceNames()
                     .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal) &&
                                    name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(name => name, StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null)
                continue;
            using var reader = new StreamReader(stream);
            yield return (name[Prefix.Length..^".json".Length], reader.ReadToEnd());
        }
    }

    private static ThemeDefinition Fallback() => new()
    {
        Id = ThemePalette.DefaultThemeId,
        Name = "Savitar",
        Colors = ThemePalette.Resolve(ThemePalette.Default),
        IsBuiltIn = true
    };

    private const string Readme = """
        Savitar Player themes
        =====================

        A theme is one .json file in this folder. It holds colours, plus an
        optional look, and nothing else: every width, height, radius, margin and
        font size lives in the interface itself, so a new theme cannot move or
        break a control. Nothing
        here is a per-widget setting - one value paints every control that uses
        it (control paints all switches, segments, chips and fields; hover paints
        every hover; accent paints the sliders, checks, play button and tab rim).

        Copy any built-in file, give it a new "id" and "name", change the colours
        you care about and delete the rest: every missing token is inherited from
        savitar.json. The Appearance window reads this folder each time it opens,
        so a saved file is available without restarting the player.

        The files the player writes here are refreshed by a new version of the
        player, because a stale copy would otherwise hide a shipped palette or a
        shipped look for good. What was there is moved to backup\ first, so an edit
        of a built-in survives: copy it back, or keep it under its own id, which
        the player never touches.

        Fields
          id      lowercase letters, digits or '-' (max 32)
          name    1-40 characters, shown in the menu
          colors  token: "#RRGGBB" (or "#AARRGGBB" when a value needs alpha)
          look    optional; names a shape the player ships and an image it may
                  wear behind the idle screen
                    "buttons":      "default" or "grand" - a shipped skin. A
                                    look owns its own corner radii, outline and
                                    display face; this file cannot set them
                    "backdrop":     a bare file name in this folder (or an image
                                    the player ships); drop your own file here
                                    with that name to replace the art
                    "backdropDim":  0 to 1, how far the image is darkened

        Colours a theme may set
          background      the window behind everything
          titleBar        the strip holding the title and the window buttons
          videoBackground the picture area and the playback bar
          surface         cards and popups
          surfaceAlt      a second surface: popup bodies, hovered list rows
          surfaceRaised   controls that sit on a surface
          surfaceSunken   inset fields
          control         every switch track, segment, chip and text box
          hover           every hover
          pressed         every pressed state
          border          ordinary outlines
          borderSoft      quiet outlines and card edges
          text            primary labels
          textMuted       secondary labels and idle icons
          textDim         section headers and hints
          accent          sliders, checked boxes, the play button, the tab rim
          gold            the switch thumb when on, selected chips, trim handles
          success / warning / danger   status colours
          liveSurface     the LIVE chip's background
          watchSurface    the WATCHING chip's background

        Derived colours (computed, never written in a file)
          tabFill tabEdge disabledText textFaint textOnAccent borderFaint
          borderStrong hairline windowHover selectedItem pill goldWash
          goldWashFaint accentWashFaint gradientStart gradientEnd
          gradientHoverStart gradientHoverEnd gradientPressedStart
          gradientPressedEnd

        System
          Not a file: the player builds it from the Windows accent colour and
          the light/dark app setting each time it is picked, so it follows the
          desktop. A system.json here would replace it, bottom layer only.

        Errors (a bad file is skipped, the player keeps its current theme)
          - a member other than id, name, colors or look, e.g. any dimension
          - a colour that is not hex
          - a look member other than buttons, backdrop or backdropDim
          - a backdrop that is a path rather than a file name
          - a missing or malformed id or name
        """;
}
