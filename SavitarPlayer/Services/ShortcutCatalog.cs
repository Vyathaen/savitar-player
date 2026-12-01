using System.Windows.Input;

namespace SavitarPlayer.Services;

/// <summary>
/// One player action. Fixed actions are shown in the keybind window for
/// reference but cannot be changed.
/// </summary>
public sealed record ShortcutDefinition(string Id, string Label, string DefaultKey, bool IsFixed = false);

/// <summary>
/// Default shortcuts, canonical key names, and translation to mpv's key syntax.
/// Key names use WPF-style text such as "Space", "Left", "Ctrl+O", "F11",
/// "1".."9", and "0".
/// </summary>
public static class ShortcutCatalog
{
    public static IReadOnlyList<ShortcutDefinition> All { get; } = new ShortcutDefinition[]
    {
        new("playPause", "Play / Pause", "Space", IsFixed: true),
        new("seekBack", "Seek back 10 seconds", "Left"),
        new("seekForward", "Seek forward 10 seconds", "Right"),
        new("volumeUp", "Volume up", "Up"),
        new("volumeDown", "Volume down", "Down"),
        new("mute", "Mute / unmute", "M"),
        new("subtitles", "Toggle subtitles", "S"),
        new("fullscreen", "Fullscreen", "Enter"),
        new("open", "Open a file", "Ctrl+O"),
        new("seek10", "Jump to 10%", "1"),
        new("seek20", "Jump to 20%", "2"),
        new("seek30", "Jump to 30%", "3"),
        new("seek40", "Jump to 40%", "4"),
        new("seek50", "Jump to 50%", "5"),
        new("seek60", "Jump to 60%", "6"),
        new("seek70", "Jump to 70%", "7"),
        new("seek80", "Jump to 80%", "8"),
        new("seek90", "Jump to 90%", "9"),
        new("seekStart", "Jump to the beginning", "0"),
        new("escape", "Exit fullscreen", "Esc", IsFixed: true)
    };

    public static Dictionary<string, string> CreateDefaults()
        => All.ToDictionary(item => item.Id, item => item.DefaultKey, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Fills in missing actions, drops unparseable or duplicate keys, and
    /// enforces the two reserved keys. Custom assignments win over defaults so
    /// a key taken by an earlier action never leaves a later action broken.
    /// </summary>
    public static Dictionary<string, string> Normalize(IReadOnlyDictionary<string, string>? configured)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var definition in All.Where(item => item.IsFixed))
        {
            resolved[definition.Id] = definition.DefaultKey;
            used.Add(definition.DefaultKey);
        }

        // First pass: keep every valid, unique custom assignment.
        foreach (var definition in All.Where(item => !item.IsFixed))
        {
            if (configured is null ||
                !configured.TryGetValue(definition.Id, out var saved) ||
                string.IsNullOrWhiteSpace(saved))
            {
                continue;
            }

            if (!TryCanonicalize(saved, out var canonical) ||
                IsReserved(canonical) ||
                used.Contains(canonical))
            {
                continue;
            }

            resolved[definition.Id] = canonical;
            used.Add(canonical);
        }

        // Second pass: fill everything else from defaults, moving to a spare
        // key only when a custom assignment already owns that default.
        foreach (var definition in All.Where(item => !item.IsFixed))
        {
            if (resolved.ContainsKey(definition.Id))
                continue;

            var candidate = CanonicalizeDefault(definition.DefaultKey);
            if (used.Contains(candidate))
                candidate = FindFallback(used);

            resolved[definition.Id] = candidate;
            used.Add(candidate);
        }

        return All.ToDictionary(
            item => item.Id,
            item => resolved[item.Id],
            StringComparer.OrdinalIgnoreCase);
    }

    public static string GetKey(IReadOnlyDictionary<string, string> shortcuts, string id)
    {
        if (shortcuts.TryGetValue(id, out var value) && !string.IsNullOrWhiteSpace(value))
            return value;
        return All.First(item => item.Id == id).DefaultKey;
    }

    public static bool TryParse(string text, out Key key, out ModifierKeys modifiers)
    {
        key = Key.None;
        modifiers = ModifierKeys.None;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= ModifierKeys.Control;
                    break;
                case "alt":
                    modifiers |= ModifierKeys.Alt;
                    break;
                case "shift":
                    modifiers |= ModifierKeys.Shift;
                    break;
                case "win":
                case "windows":
                case "meta":
                    modifiers |= ModifierKeys.Windows;
                    break;
                default:
                    return false;
            }
        }

        if (!TryParseKey(parts[^1], out key))
            return false;

        return !IsModifierKey(key) && key is not (Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed);
    }

    public static string Format(Key key, ModifierKeys modifiers)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control))
            parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt))
            parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift))
            parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows))
            parts.Add("Win");
        parts.Add(FormatKey(key));
        return string.Join("+", parts);
    }

    public static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftShift or Key.RightShift or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin;

    public static string ToMpvKey(string keyText)
    {
        if (!TryParse(keyText, out var key, out var modifiers))
            return keyText;

        var shiftOnly = modifiers == ModifierKeys.Shift;
        var name = ToMpvKeyName(key, shiftOnly);

        var prefix = string.Empty;
        if (modifiers.HasFlag(ModifierKeys.Shift) && !shiftOnly)
            prefix += "Shift+";
        if (modifiers.HasFlag(ModifierKeys.Control))
            prefix += "Ctrl+";
        if (modifiers.HasFlag(ModifierKeys.Alt))
            prefix += "Alt+";
        if (modifiers.HasFlag(ModifierKeys.Windows))
            prefix += "Meta+";

        return prefix + name;
    }

    private static bool TryCanonicalize(string text, out string canonical)
    {
        canonical = string.Empty;
        if (!TryParse(text, out var key, out var modifiers))
            return false;

        canonical = Format(key, modifiers);
        return true;
    }

    private static bool IsReserved(string text)
        => TryParse(text, out var key, out var modifiers) &&
           modifiers == ModifierKeys.None &&
           key is Key.Space or Key.Escape;

    private static string CanonicalizeDefault(string text)
        => TryCanonicalize(text, out var canonical) ? canonical : text;

    private static string FindFallback(ISet<string> used)
    {
        for (var i = 1; i <= 24; i++)
        {
            var candidate = i <= 12 ? $"F{i}" : $"Ctrl+F{i - 12}";
            if (!used.Contains(candidate))
                return candidate;
        }

        return "F24";
    }

    private static bool TryParseKey(string text, out Key key)
    {
        key = Key.None;
        if (string.IsNullOrEmpty(text))
            return false;

        if (text.Length == 1 && text[0] is >= '0' and <= '9')
        {
            key = Key.D0 + (text[0] - '0');
            return true;
        }

        if (text.Length == 1 && char.IsLetter(text[0]))
        {
            key = Key.A + (char.ToUpperInvariant(text[0]) - 'A');
            return true;
        }

        if (text.StartsWith("NumPad", StringComparison.OrdinalIgnoreCase) &&
            text.Length == 7 &&
            text[6] is >= '0' and <= '9')
        {
            key = Key.NumPad0 + (text[6] - '0');
            return true;
        }

        var normalized = text switch
        {
            "Esc" => "Escape",
            "Enter" => "Return",
            "Backspace" => "Back",
            "PageDown" => "Next",
            "PageUp" => "Prior",
            "Del" => "Delete",
            "Ins" => "Insert",
            "Num0" => "NumPad0",
            "Num1" => "NumPad1",
            "Num2" => "NumPad2",
            "Num3" => "NumPad3",
            "Num4" => "NumPad4",
            "Num5" => "NumPad5",
            "Num6" => "NumPad6",
            "Num7" => "NumPad7",
            "Num8" => "NumPad8",
            "Num9" => "NumPad9",
            _ => text
        };

        return Enum.TryParse(normalized, ignoreCase: true, out key);
    }

    private static string FormatKey(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "NumPad" + (char)('0' + (key - Key.NumPad0)),
        >= Key.A and <= Key.Z => ((char)('A' + (key - Key.A))).ToString(),
        Key.Space => "Space",
        Key.Escape => "Esc",
        Key.Return => "Enter",
        Key.Back => "Backspace",
        Key.Next => "PageDown",
        Key.Prior => "PageUp",
        Key.Delete => "Delete",
        Key.Insert => "Insert",
        Key.Capital => "CapsLock",
        Key.OemPlus => "=",
        Key.OemMinus => "-",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemPipe => "\\",
        Key.OemTilde => "`",
        _ => key.ToString()
    };

    private static readonly IReadOnlyDictionary<Key, string> ShiftedCharacters =
        new Dictionary<Key, string>
        {
            [Key.D0] = ")",
            [Key.D1] = "!",
            [Key.D2] = "@",
            [Key.D3] = "#",
            [Key.D4] = "$",
            [Key.D5] = "%",
            [Key.D6] = "^",
            [Key.D7] = "&",
            [Key.D8] = "*",
            [Key.D9] = "(",
            [Key.OemMinus] = "_",
            [Key.OemPlus] = "+",
            [Key.OemComma] = "<",
            [Key.OemPeriod] = ">",
            [Key.OemQuestion] = "?",
            [Key.OemSemicolon] = ":",
            [Key.OemQuotes] = "\"",
            [Key.OemOpenBrackets] = "{",
            [Key.OemCloseBrackets] = "}",
            [Key.OemPipe] = "|",
            [Key.OemTilde] = "~"
        };

    private static string ToMpvKeyName(Key key, bool shiftOnly)
    {
        // mpv matches the produced character, so shifted printable keys are
        // expressed as that character instead of "Shift+<key>".
        if (shiftOnly && ShiftedCharacters.TryGetValue(key, out var shifted))
            return shifted;

        return key switch
        {
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => "KP" + (char)('0' + (key - Key.NumPad0)),
            >= Key.A and <= Key.Z => shiftOnly
                ? ((char)('A' + (key - Key.A))).ToString()
                : ((char)('a' + (key - Key.A))).ToString(),
            Key.Space => "SPACE",
            Key.Escape => "ESC",
            Key.Return => "ENTER",
            Key.Back => "BACKSPACE",
            Key.Tab => "TAB",
            Key.Delete => "DEL",
            Key.Insert => "INS",
            Key.Home => "HOME",
            Key.End => "END",
            Key.Prior => "PGUP",
            Key.Next => "PGDN",
            Key.Left => "LEFT",
            Key.Right => "RIGHT",
            Key.Up => "UP",
            Key.Down => "DOWN",
            Key.OemPlus => "=",
            Key.OemMinus => "-",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            Key.OemSemicolon => ";",
            Key.OemQuotes => "'",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemPipe => "\\",
            Key.OemTilde => "`",
            _ => key.ToString()
        };
    }
}
