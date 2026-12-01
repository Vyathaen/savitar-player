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
/// The preferences card: what the interface is written in, the way to refresh the
/// pack for it, the keyboard shortcuts, and the terms the build ships under. It is
/// modeless like the other tool cards, closes when the player is clicked, and
/// re-walks itself when the language changes.
///
/// The shortcuts were a modal dialog of their own until they moved here. There is
/// no Save button now: the card is modeless and closes on a click on the player,
/// so a draft would vanish with it. A captured key is written and applied the
/// moment it is taken, which is also how every other card in the player behaves.
/// </summary>
public partial class PreferencesWindow : Window
{
    /// <summary>The list, so a label can be shown while the id stays what the
    /// service keys on: a record shown through the combo's own template came up
    /// blank (2026-11-28), and a plain string never can.</summary>
    private readonly List<string> _ids = new();

    private readonly MainWindow _player;
    private readonly Dictionary<string, string> _shortcuts;
    private readonly Dictionary<string, Button> _keyButtons = new(StringComparer.OrdinalIgnoreCase);
    private string? _capturingId;
    private bool _building;

    /// <summary>Which of the card's three subjects is showing.</summary>
    private Card _card = Card.Language;

    private enum Card
    {
        Language,
        Playback,
        Keybinds,
        About
    }

    // Read from the palette each time the pair is painted, exactly as the
    // sidebar's tabs do: the selected fill is a local value written by
    // UiFx.Select, so a theme change repaints it here rather than through the
    // template.
    private static Color TabFill => ThemeService.Color("tabFill");
    private static Color TabEdge => ThemeService.Color("accent");
    private static Color TabOnText => Colors.White;
    private static Color TabOffText => ThemeService.Color("textDim");

    public PreferencesWindow(MainWindow player, IReadOnlyDictionary<string, string>? shortcuts = null)
    {
        InitializeComponent();
        _player = player;
        Owner = player;
        _shortcuts = ShortcutCatalog.Normalize(shortcuts);
        BuildShortcutRows();
        RefreshLanguages();
        LoadPlayback();
        SelectTab(Card.Language);
        ShowVersion();

        ThemeService.Changed += OnThemeChanged;
        Closed += (_, _) => ThemeService.Changed -= OnThemeChanged;
    }

    /// <summary>Repaints the tab pair from the new palette: the fill is a local
    /// value, so a theme picked in the appearance card while this one is open
    /// would otherwise keep the old colours.</summary>
    private void OnThemeChanged(object? sender, EventArgs e)
        => SelectTab(_card, animate: false);

    private void LanguageTab_Click(object sender, RoutedEventArgs e) => SelectTab(Card.Language);

    private void PlaybackTab_Click(object sender, RoutedEventArgs e) => SelectTab(Card.Playback);

    private void KeybindsTab_Click(object sender, RoutedEventArgs e) => SelectTab(Card.Keybinds);

    private void AboutTab_Click(object sender, RoutedEventArgs e) => SelectTab(Card.About);

    /// <summary>Switches the card between its subjects. The label trio
    /// crossfades like the sidebar's VIDEO / AUDIO tabs instead of switching.</summary>
    private void SelectTab(Card card, bool animate = true)
    {
        var changed = card != _card;
        _card = card;

        LanguagePanel.Visibility = card == Card.Language ? Visibility.Visible : Visibility.Collapsed;
        PlaybackPanel.Visibility = card == Card.Playback ? Visibility.Visible : Visibility.Collapsed;
        KeybindsPanel.Visibility = card == Card.Keybinds ? Visibility.Visible : Visibility.Collapsed;
        AboutPanel.Visibility = card == Card.About ? Visibility.Visible : Visibility.Collapsed;

        // A default can be changed in Windows' own window while this card is open,
        // so the counts are read again each time the subject is shown.
        if (card == Card.Playback)
            RefreshFileTypes();

        // The first tab drawn takes its colours rather than animating into them.
        var crossfade = animate && changed && LanguageTabButton.IsLoaded;
        UiFx.Select(LanguageTabButton, card == Card.Language, crossfade, TabFill, TabOnText, TabOffText, TabEdge);
        UiFx.Select(PlaybackTabButton, card == Card.Playback, crossfade, TabFill, TabOnText, TabOffText, TabEdge);
        UiFx.Select(KeybindsTabButton, card == Card.Keybinds, crossfade, TabFill, TabOnText, TabOffText, TabEdge);
        UiFx.Select(AboutTabButton, card == Card.About, crossfade, TabFill, TabOnText, TabOffText, TabEdge);
    }

    // ------------------------------------------------------------------
    // Playback
    // ------------------------------------------------------------------

    /// <summary>Suppresses the handlers while the switches are being filled in.</summary>
    private bool _loadingPlayback;

    /// <summary>
    /// Reads the two switches from the player and the two counts from Windows. The
    /// counts are never remembered here: a default can be changed in Settings while
    /// this card is open, and a remembered number would then be a lie.
    /// </summary>
    private void LoadPlayback()
    {
        _loadingPlayback = true;
        try
        {
            MultiInstanceToggle.IsChecked = _player.Settings.AllowMultipleInstances;
            FocusPauseToggle.IsChecked = _player.Settings.PauseWhenUnfocused;
        }
        finally
        {
            _loadingPlayback = false;
        }

        RefreshFileTypes();
    }

    private void MultiInstanceToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingPlayback)
            return;

        _player.Settings.AllowMultipleInstances = MultiInstanceToggle.IsChecked == true;
        _player.PersistSettings();
    }

    private void FocusPauseToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingPlayback)
            return;

        _player.Settings.PauseWhenUnfocused = FocusPauseToggle.IsChecked == true;
        _player.PersistSettings();
    }

    private void VideoDefault_Click(object sender, RoutedEventArgs e) => MakeDefault(photos: false);

    private void PhotoDefault_Click(object sender, RoutedEventArgs e) => MakeDefault(photos: true);

    /// <summary>
    /// The shell's list is modal and returns when the user has closed it, so the
    /// counts are read afterwards instead of being assumed.
    /// </summary>
    private void MakeDefault(bool photos)
    {
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            _player.MakeDefaultFileTypes(photos);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        RefreshFileTypes();
    }

    private void RefreshFileTypes()
    {
        VideoTypesText.Text = LocalizationService.Format(
            "{0} of {1} video types open in the player",
            FileTypesService.CountDefault(photos: false),
            FileTypesService.Extensions(photos: false).Count);
        PhotoTypesText.Text = LocalizationService.Format(
            "{0} of {1} photo types open in the player",
            FileTypesService.CountDefault(photos: true),
            FileTypesService.Extensions(photos: true).Count);
    }

    // ------------------------------------------------------------------
    // Terms
    // ------------------------------------------------------------------

    /// <summary>The version this copy is, on the card that opens the terms: the
    /// two files can differ between builds, so the number belongs beside them.</summary>
    private void ShowVersion()
    {
        var version = typeof(PreferencesWindow).Assembly.GetName().Version;
        VersionText.Text = version is null
            ? "Savitar Player"
            : $"Savitar Player {version.Major}.{version.Minor}.{version.Build}";
    }

    // The ABOUT card carried an EXPORT LICENCE row until 2026-11-29: a status line
    // reading Entitlement.Current and a button that opened the unlock card. Export
    // is free now, so the row, its status line and its button are gone and nothing
    // on this card can reach UnlockDialog. The Server reinstates the row against
    // LicenceFeature.Library with the same two pieces of information.

    private void LicenseButton_Click(object sender, RoutedEventArgs e) => OpenLegal("LICENSE.txt");

    private void NoticeButton_Click(object sender, RoutedEventArgs e) => OpenLegal("NOTICE.txt");

    /// <summary>
    /// Opens a legal file that sits beside the exe in whatever the machine reads
    /// text with, so the terms a reader is asked to accept are the ones this build
    /// actually carries. A file that is missing is reported on the card rather than
    /// by a shell error dialog: a half-written install should say what it lost.
    /// </summary>
    private void OpenLegal(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, name);
        try
        {
            if (!File.Exists(path))
            {
                LegalStatusText.Text = LocalizationService.Format("Cannot find {0} beside the player.", name);
                AppLog.Write($"terms: {path} is missing");
                return;
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            LegalStatusText.Text = LocalizationService.Format("Opened {0}.", name);
            AppLog.Write($"terms: opened {path}");
        }
        catch (Exception ex)
        {
            LegalStatusText.Text = LocalizationService.Format("Cannot open {0}: {1}", name, ex.Message);
            AppLog.Write($"terms: cannot open {path}: {ex.Message}");
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowTitleBar.Attach(this);
    }

    /// <summary>Rebuilds the list from the service. Called on open and again after
    /// a pack arrives.</summary>
    public void RefreshLanguages()
    {
        _building = true;
        try
        {
            LanguageCombo.Items.Clear();
            _ids.Clear();

            var selected = -1;
            foreach (var language in LocalizationService.Languages())
            {
                _ids.Add(language.Id);
                // A language whose tour is recorded says so; the rest read the tour
                // in English, and the label is the only place that is visible
                // before the guide starts (2026-11-28).
                var label = $"{language.Name} · {language.English}";
                if (LocalizationService.IsVoiced(language.Id))
                    label += " (Voiced)";
                LanguageCombo.Items.Add(label);
                if (language.Id.Equals(LocalizationService.CurrentId, StringComparison.OrdinalIgnoreCase))
                    selected = _ids.Count - 1;
            }

            if (selected < 0 && _ids.Count > 0)
                selected = 0;
            LanguageCombo.SelectedIndex = selected;

            UpdatePackStatus();
        }
        finally
        {
            _building = false;
        }

        UiTranslator.Apply(this);
    }

    private void UpdatePackStatus()
    {
        var pack = LocalizationService.Current;
        var picture = pack.Strings.Count;
        PackStatusText.Text = picture == 0
            ? LocalizationService.T("English needs no pack.")
            : string.Format(LocalizationService.T("{0} lines translated"), picture);
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_building)
            return;

        var index = LanguageCombo.SelectedIndex;
        if (index < 0 || index >= _ids.Count)
            return;

        LocalizationService.Apply(_ids[index]);
        UpdatePackStatus();
    }

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        DownloadButton.IsEnabled = false;
        try
        {
            var index = LanguageCombo.SelectedIndex;
            var id = index >= 0 && index < _ids.Count ? _ids[index] : LocalizationService.CurrentId;
            var ok = await LocalizationService.DownloadAsync(id);
            PackStatusText.Text = ok
                ? LocalizationService.T("Pack updated.")
                : LocalizationService.T("Could not reach the pack repository; the copy in the player is still in use.");
        }
        finally
        {
            DownloadButton.IsEnabled = true;
        }
    }

    // ------------------------------------------------------------------
    // Keyboard shortcuts
    // ------------------------------------------------------------------

    private void BuildShortcutRows()
    {
        ShortcutRowsPanel.Children.Clear();
        _keyButtons.Clear();

        AddSectionHeader("FIXED");
        foreach (var definition in ShortcutCatalog.All.Where(item => item.IsFixed))
            ShortcutRowsPanel.Children.Add(CreateShortcutRow(definition, isFixed: true));

        AddSectionHeader("REBINDABLE");
        foreach (var definition in ShortcutCatalog.All.Where(item => !item.IsFixed))
            ShortcutRowsPanel.Children.Add(CreateShortcutRow(definition, isFixed: false));

        RefreshKeyButtons();
    }

    private void AddSectionHeader(string text)
    {
        ShortcutRowsPanel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextDimBrush"),
            Margin = new Thickness(2, ShortcutRowsPanel.Children.Count == 0 ? 2 : 14, 2, 4)
        });
    }

    private FrameworkElement CreateShortcutRow(ShortcutDefinition definition, bool isFixed)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = definition.Label,
            FontSize = 12.5,
            Foreground = (Brush)FindResource("TextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        grid.Children.Add(label);

        if (isFixed)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock
            {
                Text = definition.DefaultKey,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            panel.Children.Add(new TextBlock
            {
                Text = "fixed",
                FontSize = 9.5,
                Foreground = (Brush)FindResource("TextDimBrush"),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });

            var badge = new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"),
                BorderBrush = (Brush)FindResource("BorderSoftBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(12, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                Child = panel
            };
            Grid.SetColumn(badge, 1);
            grid.Children.Add(badge);
        }
        else
        {
            var button = new Button
            {
                Style = (Style)FindResource("KeyButtonStyle"),
                Content = ShortcutCatalog.GetKey(_shortcuts, definition.Id),
                Tag = definition.Id
            };
            button.Click += KeyButton_Click;
            Grid.SetColumn(button, 1);
            grid.Children.Add(button);
            _keyButtons[definition.Id] = button;
        }

        return new Border
        {
            BorderBrush = (Brush)FindResource("BorderSoftBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(2, 6, 2, 6),
            Child = grid
        };
    }

    private void KeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        _capturingId = id;
        RefreshKeyButtons();
        SetHint("Press the new key combination, or Esc to cancel.", isError: false);
    }

    private void RefreshKeyButtons()
    {
        foreach (var (id, button) in _keyButtons)
        {
            var capturing = string.Equals(id, _capturingId, StringComparison.OrdinalIgnoreCase);
            button.Content = capturing ? "Press a key…" : ShortcutCatalog.GetKey(_shortcuts, id);
            button.Background = capturing
                ? (Brush)FindResource("AccentBrush")
                : (Brush)FindResource("SurfaceBrush");
            button.Foreground = capturing
                ? Brushes.White
                : (Brush)FindResource("TextBrush");
            button.BorderBrush = capturing
                ? (Brush)FindResource("AccentBrush")
                : (Brush)FindResource("BorderBrush");
        }
    }

    private void SetHint(string text, bool isError)
    {
        ShortcutHintText.Text = text;
        ShortcutHintText.Foreground = (Brush)FindResource(isError ? "DangerBrush" : "TextDimBrush");
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Nothing is captured until a key chip is clicked, so the card keeps its
        // ordinary keyboard behaviour (the language combo, the buttons) the rest
        // of the time.
        if (_capturingId is null)
            return;

        e.Handled = true;
        if (e.IsRepeat)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (ShortcutCatalog.IsModifierKey(key) ||
            key is Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            SetHint("Press a non-modifier key.", isError: true);
            return;
        }

        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            _capturingId = null;
            RefreshKeyButtons();
            SetHint("Rebinding cancelled.", isError: false);
            return;
        }

        if (key == Key.Space && Keyboard.Modifiers == ModifierKeys.None)
        {
            SetHint("Space is reserved for Play / Pause.", isError: true);
            return;
        }

        var text = ShortcutCatalog.Format(key, Keyboard.Modifiers);
        foreach (var definition in ShortcutCatalog.All)
        {
            if (string.Equals(definition.Id, _capturingId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.Equals(ShortcutCatalog.GetKey(_shortcuts, definition.Id), text,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            SetHint($"{text} is already used by \"{definition.Label}\".", isError: true);
            return;
        }

        _shortcuts[_capturingId] = text;
        _capturingId = null;
        RefreshKeyButtons();
        await ApplyShortcutsAsync();
    }

    private async void ResetShortcuts_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (id, value) in ShortcutCatalog.CreateDefaults())
            _shortcuts[id] = value;

        _capturingId = null;
        RefreshKeyButtons();
        await ApplyShortcutsAsync();
        SetHint("Defaults restored.", isError: false);
    }

    /// <summary>Hands the table to the player, which stores it and pushes it onto
    /// both the window and the running mpv instance.</summary>
    private async Task ApplyShortcutsAsync()
    {
        SetHint("Changes are stored for this Windows user.", isError: false);
        await _player.ApplyShortcutsAsync(_shortcuts);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
