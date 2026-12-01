using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using SavitarPlayer.Interop;
using SavitarPlayer.Services;
using SavitarPlayer.Services.Share;

namespace SavitarPlayer;

/// <summary>State the panel shows for the share this PC is hosting.</summary>
public sealed record ShareHostInfo(string Address, string FileName, int Clients, double AudioDelay);

public partial class ShareWindow : Window
{
    private ShareHostInfo? _host;
    private string? _fileName;
    private string? _clientName;
    private IReadOnlyList<DiscoveredShare> _shares = Array.Empty<DiscoveredShare>();
    private bool _refreshing;
    private bool _settingOptions;

    public event EventHandler? StartHostRequested;
    public event EventHandler? StopHostRequested;
    public event EventHandler? RefreshRequested;
    public event EventHandler? LeaveRequested;
    public event EventHandler<DiscoveredShare>? JoinRequested;
    public event EventHandler? OptionsChanged;

    public ShareWindow()
    {
        InitializeComponent();
        // The card follows the interface language, like every other window: its
        // tree is walked once it exists, and a language change re-walks it through
        // UiTranslator.Apply's pass over the open windows (2026-11-28).
        Loaded += (_, _) => UiTranslator.Apply(this);
        _settingOptions = true;
        BufferCombo.ItemsSource = ShareRules.BufferChoices;
        BufferCombo.DisplayMemberPath = nameof(ShareBufferChoice.Label);
        BufferCombo.SelectedIndex = 0;
        LocalSettingsCheck.IsChecked = true;
        _settingOptions = false;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // One of the two windows that keep Windows' own title bar; the shared
        // helper paints it from the theme and keeps it painted on a theme switch
        // (see WindowTitleBar).
        WindowTitleBar.Attach(this);
    }

    /// <summary>The cushion this viewer asks the host for, in seconds.</summary>
    public double BufferSeconds => BufferCombo.SelectedItem is ShareBufferChoice choice
        ? choice.Seconds
        : ShareRules.DefaultBufferSeconds;

    /// <summary>True to play the shared video through this PC's own picture
    /// chain (upscaling, debanding, frame generation) instead of source frames.</summary>
    public bool UsePlayerSettings => LocalSettingsCheck.IsChecked == true;

    public void SetOptions(double bufferSeconds, bool usePlayerSettings)
    {
        if (Math.Abs(BufferSeconds - bufferSeconds) < 0.001 && UsePlayerSettings == usePlayerSettings)
            return;

        _settingOptions = true;
        try
        {
            var match = ShareRules.BufferChoices
                .FirstOrDefault(choice => Math.Abs(choice.Seconds - bufferSeconds) < 0.001);
            BufferCombo.SelectedItem = match ?? ShareRules.BufferChoices[0];
            LocalSettingsCheck.IsChecked = usePlayerSettings;
        }
        finally
        {
            _settingOptions = false;
        }
    }

    private void BufferCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingOptions)
            OptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LocalSettingsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_settingOptions)
            OptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetFile(string? fileName)
    {
        _fileName = fileName;
        Render();
    }

    public void SetHost(ShareHostInfo? host)
    {
        _host = host;
        Render();
    }

    public void SetClientMode(string? name)
    {
        _clientName = name;
        Render();
    }

    public void SetShares(IReadOnlyList<DiscoveredShare> shares)
    {
        _shares = shares;
        SharesList.ItemsSource = shares.Select(share => new ShareRow(share)).ToList();
        DiscoveryText.Text = shares.Count == 0
            ? "No watch parties found. Start one on another PC, then press Refresh."
            : $"{shares.Count} watch part{(shares.Count == 1 ? "y" : "ies")} found on this network.";
        RefreshJoin();
    }

    public void SetBusy(bool busy)
    {
        _refreshing = busy;
        RefreshButton.IsEnabled = !busy;
        HostButton.IsEnabled = !busy &&
                               (_fileName is not null || _host is not null) &&
                               (_clientName is null || _host is not null);
        RefreshJoin();
        if (busy)
            DiscoveryText.Text =
                LocalizationService.T("Looking for watch parties on this network…");
    }

    public void SetStatus(string text, bool isError = false)
    {
        StatusText.Text = text;
        StatusText.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Foreground = (Brush)FindResource(isError ? "DangerBrush" : "TextMutedBrush");
    }

    private void Render()
    {
        var fileName = _host?.FileName ?? _fileName;
        HostFileText.Text = fileName ?? LocalizationService.T("No video loaded");
        HostFileText.Foreground = (Brush)FindResource(fileName is null ? "TextMutedBrush" : "TextBrush");

        var hosting = _host is not null;
        HostButton.Content = hosting ? "End the party" : "Start a watch party";
        HostButton.IsEnabled = !_refreshing && (fileName is not null || hosting) &&
                               (_clientName is null || hosting);

        HostAddressText.Visibility = hosting ? Visibility.Visible : Visibility.Collapsed;
        HostDetailText.Visibility = hosting ? Visibility.Visible : Visibility.Collapsed;
        if (_host is { } host)
        {
            HostStateText.Text = _clientName is null
                ? LocalizationService.T("Hosting a watch party")
                : LocalizationService.Format("Also watching {0}'s party", _clientName);
            HostAddressText.Text = host.Address;
            var viewers = host.Clients == 1
                ? LocalizationService.T("1 viewer connected")
                : LocalizationService.Format("{0} viewers connected", host.Clients);
            HostDetailText.Text = host.Clients == 0
                ? LocalizationService.T("No viewer yet. On the other PC, open Savitar Player and press Party.")
                : LocalizationService.Format(
                    "{0} · host audio is delayed {1} s to match the viewer's picture",
                    viewers, host.AudioDelay.ToString("0.00"));
        }
        else if (_clientName is { } name)
        {
            HostStateText.Text =
                LocalizationService.Format("Watching {0}'s party · sound plays here too", name);
            HostAddressText.Visibility = Visibility.Visible;
            HostAddressText.Text = LocalizationService.T(
                "Both PCs play the sound; with the low-latency buffer the host delays its own by that much so both stay together.");
            HostDetailText.Visibility = Visibility.Collapsed;
        }
        else
        {
            HostStateText.Text = LocalizationService.T("No party open");
        }

        LeaveButton.Visibility = _clientName is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshJoin();
    }

    private void RefreshJoin()
    {
        JoinButton.IsEnabled = !_refreshing && SharesList.SelectedItem is ShareRow;
    }

    private void HostButton_Click(object sender, RoutedEventArgs e)
    {
        if (_host is null)
            StartHostRequested?.Invoke(this, EventArgs.Empty);
        else
            StopHostRequested?.Invoke(this, EventArgs.Empty);
    }

    private void LeaveButton_Click(object sender, RoutedEventArgs e)
        => LeaveRequested?.Invoke(this, EventArgs.Empty);

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
        => RefreshRequested?.Invoke(this, EventArgs.Empty);

    private void SharesList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        => RefreshJoin();

    private void JoinButton_Click(object sender, RoutedEventArgs e)
    {
        if (SharesList.SelectedItem is ShareRow row)
            JoinRequested?.Invoke(this, row.Share);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>One row in the discovery list; ToString is what the ListBox draws.</summary>
    private sealed class ShareRow
    {
        public ShareRow(DiscoveredShare share) => Share = share;

        public DiscoveredShare Share { get; }

        public override string ToString()
        {
            var state = Share.Paused ? "paused" : "playing";
            var size = Share.Width > 0 && Share.Height > 0
                ? $"{Share.Width}×{Share.Height}"
                : "size unknown";
            var look = Share.IsHdr ? " · HDR" : string.Empty;
            var bitrate = Share.BitrateMbps > 0.5
                ? string.Create(CultureInfo.InvariantCulture, $" · {Share.BitrateMbps:0.#} Mb/s")
                : string.Empty;
            return $"{Share.Name} · {Share.FileName} · {size}{look}{bitrate} · " +
                   $"{ShareRules.FormatClock(Share.Position)} / " +
                   $"{ShareRules.FormatClock(Share.Duration)} · {state}" +
                   (Share.Delay > 0.01
                       ? string.Create(CultureInfo.InvariantCulture, $" · audio offset {Share.Delay:0.00} s")
                       : string.Empty);
        }
    }
}
