namespace SavitarPlayer.Services;

/// <summary>
/// One shape of the shell: how square its controls are, how heavy their outline
/// is and what face the display text wears. Deliberately a tiny set - a look may
/// not carry measurements in a theme file, so every number a skin uses has to be
/// written here first, where it can be looked at and tested.
/// </summary>
public readonly record struct LookSkin(
    string Name,
    double ControlRadius,
    double CardRadius,
    double BadgeRadius,
    double Outline,
    string DisplayFont,
    bool Glass = false);

/// <summary>
/// The looks a theme file may name (<see cref="ThemeLook.Buttons"/>). An unknown
/// name resolves to <see cref="Default"/> and is logged: a theme from a newer
/// build must still open, and it must not change the shell's shape by accident.
/// </summary>
public static class LookCatalog
{
    public const string DefaultName = "default";

    /// <summary>The shipped shell, unchanged: the radii the templates carried as
    /// literals before looks existed, rounded onto one value per family.</summary>
    public static readonly LookSkin Default = new(
        DefaultName,
        ControlRadius: 7,
        CardRadius: 12,
        BadgeRadius: 24,
        Outline: 1,
        DisplayFont: "Segoe UI Variable Display, Segoe UI");

    /// <summary>
    /// The Grand look: a squared, thick-outlined HUD. Controls lose their
    /// rounding (2 px), cards keep just enough to read as panels (3 px), the
    /// outline doubles to 2 px and the display face becomes Bahnschrift Semi
    /// Condensed - the narrow grotesque a HUD uses, and a variable font Windows
    /// 10 and 11 ship, so nothing has to be bundled.
    /// </summary>
    public static readonly LookSkin Grand = new(
        "grand",
        ControlRadius: 2,
        CardRadius: 3,
        BadgeRadius: 6,
        Outline: 2,
        DisplayFont: "Bahnschrift SemiCondensed, Bahnschrift, Segoe UI Variable Display");

    /// <summary>
    /// The frosted glass look: the shell's own geometry, a little softer (10 / 14 /
    /// 18 px), with the window's backdrop handed to the system.
    /// <see cref="Glass"/> is the only one of a skin's traits the shell acts on
    /// outside XAML - it asks Windows 11 for its acrylic backdrop, a real blur of
    /// whatever sits behind the window, so a theme with translucent surfaces
    /// refracts the desktop instead of showing a picture of it.
    /// </summary>
    public static readonly LookSkin Frost = new(
        "frost",
        ControlRadius: 10,
        CardRadius: 14,
        BadgeRadius: 18,
        Outline: 1,
        DisplayFont: "Segoe UI Variable Display, Segoe UI",
        Glass: true);

    public static IReadOnlyList<LookSkin> All { get; } = new[] { Default, Grand, Frost };

    /// <summary>The named look, or <see cref="Default"/> when the player does not
    /// ship that name.</summary>
    public static LookSkin Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return Default;

        foreach (var skin in All)
        {
            if (skin.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
                return skin;
        }

        AppLog.Write($"theme: look \"{name}\" is not shipped, using {DefaultName}");
        return Default;
    }
}
