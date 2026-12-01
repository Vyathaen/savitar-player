namespace SavitarPlayer.Services;

/// <summary>
/// The materials a theme may name and the treatments a glyph may wear. Both are
/// shipped names, resolved here in code, for the same reason
/// <see cref="LookCatalog"/> exists: a theme file names a surface the player
/// already knows how to make, it never brings a texture, a shader or a size of
/// its own.
/// </summary>
public static class MaterialCatalog
{
    /// <summary>Every material this build can generate.</summary>
    public static readonly IReadOnlyList<string> Names = new[]
    {
        "wood", "sand", "snow", "leaves", "spring", "carbon", "metal", "anime"
    };

    /// <summary>
    /// How the icons sit on that material. <c>burn</c> chars a mark into wood: a
    /// dark glyph with a warm rim. <c>draw</c> presses it into sand or speaks of
    /// ink: a soft dark glyph with a blurred edge. <c>emboss</c> raises it off
    /// metal with a hard one-pixel shadow. <c>frost</c> is the lit lower edge the
    /// glass look uses. <c>none</c> leaves the glyph as the palette drew it.
    /// </summary>
    public static readonly IReadOnlyList<string> Treatments = new[]
    {
        "none", "burn", "draw", "emboss", "frost"
    };

    /// <summary>How much of a surface panel covers the material under it. A
    /// material theme wants the grain to show through the cards, but a label sits
    /// on those cards: at 0.72 the surface still darkens the texture enough for
    /// light text, and the grain is plainly there.</summary>
    public const double PanelAlpha = 0.70;

    /// <summary>The bar keeps more of its own colour than a panel does, so the
    /// controls on it stay readable over a strong grain.</summary>
    public const double BarAlpha = 0.64;

    /// <summary>The video surface carries the idle screen and both bars, so it
    /// keeps enough of the theme's own colour to hold light text while still
    /// letting the material read through the whole window.</summary>
    public const double VideoAlpha = 0.52;

    /// <summary>A material name, or null for "none" and for a name this build does
    /// not ship.</summary>
    public static string? Normalize(string? material)
    {
        if (string.IsNullOrWhiteSpace(material))
            return null;

        var name = material.Trim().ToLowerInvariant();
        if (name is "none" or "plain" or "off")
            return null;

        return Names.Contains(name) ? name : null;
    }

    /// <summary>True when the name is one of the shipped materials.</summary>
    public static bool IsKnown(string? material)
        => material is not null && Names.Contains(material.Trim().ToLowerInvariant());

    /// <summary>A glyph treatment name, defaulting to <c>none</c>.</summary>
    public static string NormalizeTreatment(string? treatment)
    {
        if (string.IsNullOrWhiteSpace(treatment))
            return "none";

        var name = treatment.Trim().ToLowerInvariant();
        return Treatments.Contains(name) ? name : "none";
    }

    /// <summary>How a shipped theme's icons sit on its material, when the file
    /// does not say. Wood and leaves take a charred mark, sand, grass and the
    /// anime surface take an inked one, metal and carbon are embossed, snow gets
    /// the glass look's lit edge.</summary>
    public static string IconsForTheme(string themeId) => themeId.ToLowerInvariant() switch
    {
        "winter" => "frost",
        "summer" => "draw",
        "fall" => "burn",
        "spring" => "draw",
        "carbon-fibre" => "emboss",
        "metal" => "emboss",
        "anime" => "draw",
        "wood" => "burn",
        _ => "none"
    };

    /// <summary>The material a theme wears when it names none of its own.</summary>
    public static string? ForTheme(string themeId) => themeId.ToLowerInvariant() switch
    {
        "winter" => "snow",
        "summer" => "sand",
        "fall" => "leaves",
        "spring" => "spring",
        "carbon-fibre" => "carbon",
        "metal" => "metal",
        "anime" => "anime",
        "wood" => "wood",
        _ => null
    };
}
