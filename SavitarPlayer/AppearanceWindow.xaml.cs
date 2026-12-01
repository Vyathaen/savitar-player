using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SavitarPlayer.Controls;
using SavitarPlayer.Services;

namespace SavitarPlayer;

/// <summary>
/// The Appearance window: one card per theme, each painted in the palette it
/// offers, so a theme can be judged before it is chosen. Picking a card applies
/// it live - this window repaints itself through the same dynamic brushes as the
/// player, so the whole app changes while the film keeps playing - and the main
/// window remembers the id.
///
/// The list is the themes folder plus the generated System theme, rebuilt on
/// every open and after every apply: a file dropped in while the player runs
/// appears here, and System re-reads the Windows accent each time it is picked.
/// </summary>
public partial class AppearanceWindow : Window
{
    private static readonly string[] SwatchTokens =
        ["background", "surfaceRaised", "control", "accent", "gold"];

    private readonly Action<string> _apply;

    public AppearanceWindow(string? currentId, Action<string> apply)
    {
        InitializeComponent();
        UiFx.FadeInWindow(this, 160);
        _apply = apply;
        ThemeService.Reload();
        BuildCards();
        // The card's labels follow the interface language like the rest of the
        // shell; the walk waits for the tree BuildCards just made (2026-11-28).
        Loaded += (_, _) => UiTranslator.Apply(this);
        ThemeService.Changed += ThemeChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        ThemeService.Changed -= ThemeChanged;
        base.OnClosed(e);
    }

    /// <summary>Every apply repaints the cards, because the selected ring moved
    /// and (for System) the palette itself may have been re-read.</summary>
    private void ThemeChanged(object? sender, EventArgs e) => BuildCards();

    private void BuildCards()
    {
        CardPanel.Children.Clear();

        var count = ThemeService.Themes.Count;
        CountText.Text = LocalizationService.Format(
            count == 1
                ? "{0} theme · System follows the Windows accent and light/dark mode."
                : "{0} themes · System follows the Windows accent and light/dark mode.",
            count);

        foreach (var theme in ThemeService.Themes)
            CardPanel.Children.Add(CreateCard(theme));
    }

    private Button CreateCard(ThemeDefinition theme)
    {
        var selected = theme.Id.Equals(ThemeService.Current.Id, StringComparison.OrdinalIgnoreCase);

        var card = new Button
        {
            Style = (Style)FindResource("ThemeCardStyle"),
            Width = 205,
            Height = 116,
            Margin = new Thickness(5),
            Tag = theme.Id,
            ToolTip = theme.IsBuiltIn ? $"Built in · {theme.Id}" : theme.Path,
            Background = BrushOf(theme, "surface"),
            BorderBrush = BrushOf(theme, selected ? "accent" : "border"),
            BorderThickness = new Thickness(selected ? 2 : 1)
        };

        var stack = new StackPanel();
        stack.Children.Add(SwatchStrip(theme));

        stack.Children.Add(new TextBlock
        {
            Text = theme.Name,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(theme, "text"),
            Margin = new Thickness(1, 9, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        // The look line matters most on the card that is in force, so it stays
        // and "Selected" follows it rather than replacing it.
        var look = SubtitleOf(theme);
        var note = selected
            ? look.Length == 0
                ? LocalizationService.T("Selected")
                : LocalizationService.Format("{0} - selected", look)
            : look;
        if (!string.IsNullOrEmpty(note))
        {
            stack.Children.Add(new TextBlock
            {
                Text = note,
                FontSize = 10,
                Foreground = BrushOf(theme, selected ? "accent" : "textMuted"),
                Margin = new Thickness(1, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        card.Content = stack;
        card.Click += (_, _) => _apply(theme.Id);
        return card;
    }

    /// <summary>
    /// Only System needs a word under its name: every other card is just the
    /// theme. "Your file" would be wrong for the shipped palettes anyway, since
    /// their template copies in the themes folder parse as user files.
    /// </summary>
    private static string SubtitleOf(ThemeDefinition theme)
    {
        if (theme.Id.Equals(SystemTheme.ThemeId, StringComparison.OrdinalIgnoreCase))
            return LocalizationService.T("Follows Windows");

        // A look changes the shell itself, not only its colours (0.60.78), so the
        // card says which parts of the window it rewrites.
        var hud = !theme.Look.Buttons.Equals(LookCatalog.DefaultName, StringComparison.OrdinalIgnoreCase);
        if (hud && theme.Look.HasBackdrop)
            return LocalizationService.T("HUD buttons · poster art");
        if (hud)
            return LocalizationService.T("HUD buttons");
        return theme.Look.HasBackdrop ? LocalizationService.T("Poster art") : string.Empty;
    }

    /// <summary>
    /// Five bands of the theme's own colours: the surface it sits on, the two
    /// greys controls use, then its accent and second accent. Enough to tell
    /// Winter from Frost Glass at a glance.
    /// </summary>
    private static FrameworkElement SwatchStrip(ThemeDefinition theme)
    {
        var strip = new Grid { Height = 40 };
        for (var column = 0; column < SwatchTokens.Length; column++)
        {
            strip.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });

            var cell = new Border { Background = BrushOf(theme, SwatchTokens[column]) };
            Grid.SetColumn(cell, column);
            strip.Children.Add(cell);
        }

        var frame = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderBrush = BrushOf(theme, "border"),
            BorderThickness = new Thickness(1),
            Child = strip
        };

        // A Border does not clip its child to its radius, and these bands are
        // full-bleed, so the frame clips them itself once it knows its size.
        frame.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
                return;
            frame.Clip = new RectangleGeometry(
                new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 8, 8);
        };

        return frame;
    }

    private static SolidColorBrush BrushOf(ThemeDefinition theme, string token)
    {
        var brush = new SolidColorBrush(ThemeService.ColorOf(theme, token));
        brush.Freeze();
        return brush;
    }

    private void ThemeFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ThemeService.Reload();
            Directory.CreateDirectory(ThemeService.Folder);
            Process.Start(new ProcessStartInfo { FileName = ThemeService.Folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            CountText.Text = LocalizationService.Format("Cannot open the themes folder: {0}", ex.Message);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => RequestClose();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        RequestClose();
    }

    /// <summary>True once the close fade has started, so the real Close below is
    /// not routed back into a second fade.</summary>
    private bool _closing;

    /// <summary>
    /// Every close leaves through here - the title row's X, Esc and the player
    /// dismissing the card - so the card sinks and fades like the calibration
    /// card instead of being cut away from the picture (0.60.83). The open fade
    /// had existed since the window shipped; its close never did.
    /// </summary>
    private async void RequestClose()
    {
        if (_closing)
            return;

        _closing = true;
        await UiFx.FadeOutWindow(this, 160, 0.97, 8);

        // Off the Closing event's own stack: with motion turned off the fade
        // completes synchronously, and closing from inside the handler that has
        // just cancelled the close throws.
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal,
            new Action(Close));
    }

    /// <summary>A close that did not come from a control - Alt+F4, or the player
    /// taking the card down with its owner - is turned into the same fade.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closing)
        {
            e.Cancel = true;
            RequestClose();
            return;
        }

        base.OnClosing(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The mouse button was released before the drag started.
        }
    }
}
