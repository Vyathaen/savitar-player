using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SavitarPlayer.Services;

/// <summary>
/// Puts the interface into the chosen language without a markup extension on
/// every label: after a window loads (and again whenever the language changes) it
/// walks the tree and swaps each literal for the pack's line for it. A string the
/// pack does not carry is left exactly as it was, so a half-written pack costs
/// nothing and runtime text - a timecode, a bitrate, a file name - is never
/// touched by accident.
///
/// Each element remembers the English it had and what was written over it. When
/// the window is re-walked, an element still holding what was written is restored
/// from its English first; one that has changed since (a label the player updates)
/// is treated as a new English string, which is what keeps a switching label from
/// being translated twice.
/// </summary>
public static class UiTranslator
{
    private sealed class Entry
    {
        public string? English;
        public string? Written;
    }

    private static readonly ConditionalWeakTable<DependencyObject, Entry> Records = new();

    /// <summary>Translates everything reachable from <paramref name="root"/>.</summary>
    public static void Apply(DependencyObject? root)
    {
        if (root is null)
            return;

        try
        {
            Walk(root, new HashSet<DependencyObject>());

            // Tool cards are separate windows, so a language change has to reach them
            // too; a fresh set per window keeps a card from being walked twice.
            foreach (Window window in Application.Current?.Windows ?? new WindowCollection())
                if (window != root && window.IsVisible)
                    Walk(window, new HashSet<DependencyObject>());
        }
        catch (Exception ex)
        {
            // A language must never be able to take the window down: the worst an
            // unfinished tree is worth is a partly translated screen, in the log.
            AppLog.Write("language: translation pass failed: " + ex.Message);
        }
    }

    /// <summary>Translates one window and every window it owns that is open.</summary>
    public static void ApplyWindow(Window? window) => Apply(window);

    private static void Walk(DependencyObject node, HashSet<DependencyObject> visited)
    {
        if (!visited.Add(node))
            return;

        switch (node)
        {
            case Window window:
                Swap(window, window.Title, value => window.Title = value);
                break;
            case TextBlock text:
                Swap(text, text.Text, value => text.Text = value);
                break;
            case ContentControl content when content.Content is string literal:
                Swap(content, literal, value => content.Content = value);
                break;
        }

        if (node is FrameworkElement { ToolTip: string tip } element)
            Swap(element, tip, value => element.ToolTip = value);

        foreach (var child in Children(node))
            Walk(child, visited);
    }

    /// <summary>The visual children - templates included - plus any logical child
    /// that is a visual but has no visual parent of its own, which is a popup's
    /// content and nothing else. A RowDefinition and its siblings are logical
    /// children too and are not visuals, so they are left alone: reading a visual
    /// tree from one throws.</summary>
    private static IEnumerable<DependencyObject> Children(DependencyObject node)
    {
        if (node is not Visual)
        {
            foreach (var logical in LogicalTreeHelper.GetChildren(node).OfType<Visual>())
                yield return logical;
            yield break;
        }

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var index = 0; index < count; index++)
            yield return VisualTreeHelper.GetChild(node, index);

        foreach (var logical in LogicalTreeHelper.GetChildren(node).OfType<Visual>())
            if (VisualTreeHelper.GetParent(logical) is null)
                yield return logical;
    }

    private static void Swap(DependencyObject owner, string? current, Action<string> write)
    {
        if (string.IsNullOrEmpty(current))
            return;

        var record = Records.GetOrCreateValue(owner);

        // What the element holds now is either what we wrote last time (so the
        // English is the one we kept) or a value the player set since (so the
        // English is this value).
        var english = record.Written is not null && record.Written == current
            ? record.English ?? current
            : current;

        var translated = LocalizationService.T(english);
        record.English = english;
        record.Written = translated;

        if (translated != current)
            write(translated);
    }
}
