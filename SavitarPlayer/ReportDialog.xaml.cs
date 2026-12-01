using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using SavitarPlayer.Controls;
using SavitarPlayer.Services;

namespace SavitarPlayer;

/// <summary>
/// The bug report card. One screen: what happened, a screenshot that was just
/// taken of the window (optional), the log and diagnostics (optional), and a
/// statement of exactly what leaves the PC - because a report that is sent
/// silently is not one a user can consent to.
///
/// The dialog does no collecting of its own: <see cref="ReportSink"/> builds the
/// payload, and this card only decides which optional parts go in it. The log it
/// sends is the one on disk, which was written through <see cref="LogSafe"/> - so
/// there is nothing to redact here, by construction.
/// </summary>
public partial class ReportDialog : Window
{
    private readonly AppSettings _settings;

    /// <summary>The window as grabbed when the card opened, kept so a tick can put
    /// it back after it was unticked or replaced by a paste.</summary>
    private byte[]? _captured;

    /// <summary>What the report will actually carry - the grab, or a picture pasted
    /// from the clipboard - and null while the box is unticked.</summary>
    private byte[]? _image;

    /// <summary>Guards the tick when this code sets it, so attaching a paste does
    /// not fire the handler that would attach the window grab over it.</summary>
    private bool _syncingBox;

    /// <summary>The box's own label, kept before a failed grab renames it, so a
    /// successful paste can put the label back.</summary>
    private string? _screenshotLabel;

    private bool _sending;

    /// <summary>True once the close fade has started, so the real Close below is
    /// not routed back into a second fade.</summary>
    private bool _closing;

    /// <summary>True while a report is on its way. The player does not take the
    /// card down mid-send: the status line and the only Close live here.</summary>
    internal bool IsSending => _sending;

    /// <summary>
    /// <paramref name="captured"/> is a grab the caller already took, before the
    /// click that opened this card closed the cards standing over the player. When
    /// it is there it is the report's picture, and nothing is grabbed a second
    /// time - a later grab would show the player only, which is the picture this
    /// argument exists to avoid (2026-11-30).
    /// </summary>
    public ReportDialog(AppSettings settings, byte[]? captured = null)
    {
        _settings = settings;
        _captured = captured;
        InitializeComponent();
        UiFx.FadeInWindow(this, 160);

        Loaded += async (_, _) =>
        {
            UiTranslator.Apply(this);
            _screenshotLabel = ScreenshotBox.Content as string;
            DescriptionBox.Focus();
            await CaptureAsync();
            UpdateSummary();
        };

        DescriptionBox.TextChanged += (_, _) => UpdateSummary();
        // The contact line is part of what the summary names, so typing in it has to
        // refresh the count the same way the description does - otherwise the card
        // says "not given" over a filled box.
        ContactBox.TextChanged += (_, _) => UpdateSummary();
        ScreenshotBox.Checked += (_, _) =>
        {
            if (!_syncingBox && _image is null)
                Attach(_captured);
            UpdateSummary();
        };
        ScreenshotBox.Unchecked += (_, _) =>
        {
            if (!_syncingBox)
                Detach();
            UpdateSummary();
        };
        LogsBox.Checked += (_, _) => UpdateSummary();
        LogsBox.Unchecked += (_, _) => UpdateSummary();
    }

    /// <summary>
    /// What the report carries, and what the card shows: one place, so the tick,
    /// the preview and the summary cannot disagree. A null image is "nothing
    /// attached", which is also how unticking the box removes a picture.
    /// </summary>
    private void Attach(byte[]? jpeg)
    {
        _image = jpeg;

        if (jpeg is null)
        {
            ScreenshotPreview.Source = null;
            ScreenshotPreview.Visibility = Visibility.Collapsed;
            SyncBox(false);
            return;
        }

        var image = new BitmapImage();
        using (var stream = new System.IO.MemoryStream(jpeg))
        {
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
        }

        image.Freeze();
        ScreenshotPreview.Source = image;
        ScreenshotPreview.Visibility = Visibility.Visible;

        // A paste can arrive after a grab that failed, which had disabled the box
        // and renamed it: the picture is evidence the report has one, so undo both.
        if (_screenshotLabel is not null && !ScreenshotBox.IsEnabled)
        {
            ScreenshotBox.IsEnabled = true;
            ScreenshotBox.Content = _screenshotLabel;
        }

        SyncBox(true);
    }

    private void Detach()
    {
        _image = null;
        ScreenshotPreview.Source = null;
        ScreenshotPreview.Visibility = Visibility.Collapsed;
    }

    private void SyncBox(bool ticked)
    {
        _syncingBox = true;
        ScreenshotBox.IsChecked = ticked;
        _syncingBox = false;
    }

    /// <summary>
    /// Ctrl+V with an image on the clipboard attaches it instead of pasting text.
    /// Text wins when the clipboard holds any - a user copying a log line means to
    /// paste a log line - and the paste is only taken when the card is idle.
    /// </summary>
    private bool TryAttachFromClipboard()
    {
        if (_sending || DescriptionBox.IsReadOnly)
            return false;

        try
        {
            if (Clipboard.ContainsText())
                return false;

            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
            {
                AttachPasted(image);
                return true;
            }

            if (Clipboard.ContainsFileDropList())
            {
                foreach (string? path in Clipboard.GetFileDropList())
                {
                    if (path is null || !MediaFormats.IsImage(path))
                        continue;
                    AttachFile(path);
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("report: clipboard read failed - " + ex.GetType().Name);
        }

        return false;
    }

    private void AttachPasted(BitmapSource image)
    {
        var jpeg = ScreenGrab.EncodeJpeg(image);
        if (jpeg is null)
        {
            ShowStatus(LocalizationService.T("Could not read that image."), false);
            return;
        }

        Attach(jpeg);
        AppLog.Write($"report: pasted a screenshot ({jpeg.Length / 1024} KB)");
        ShowStatus(LocalizationService.T("Screenshot attached from the clipboard."), true);
        UpdateSummary();
    }

    private void AttachFile(string path)
    {
        try
        {
            var image = new BitmapImage();
            using (var stream = System.IO.File.OpenRead(path))
            {
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
            }

            image.Freeze();
            AttachPasted(image);
        }
        catch (Exception ex)
        {
            AppLog.Write("report: image file failed - " + ex.GetType().Name);
            ShowStatus(LocalizationService.T("Could not read that image."), false);
        }
    }

    private async Task CaptureAsync()
    {
        // A picture taken before the card opened is already the right one: it is
        // the only one that can still show the cards the click dismissed.
        if (_captured is not null)
        {
            Attach(_captured);
            UpdateSummary();
            return;
        }

        // Off the UI thread: the blit and the JPEG encode are tens of milliseconds,
        // and the card is open by then, so nothing here should block the first paint.
        var owner = Owner;
        if (owner is null)
            return;

        // The handle is read here, on the UI thread, because reading it from the
        // pool throws - the capture itself is the only part that leaves.
        var handle = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
        _captured = await Task.Run(() => ScreenGrab.CaptureJpeg(handle));
        if (_captured is null)
        {
            SyncBox(false);
            ScreenshotBox.IsEnabled = false;
            ScreenshotBox.Content = LocalizationService.T("Screenshot unavailable for this window");
            return;
        }

        // A paste that landed while the grab was still encoding wins: it is the
        // picture the user chose, and it arrived after this one started.
        if (_image is null)
            Attach(_captured);

        UpdateSummary();
    }

    private bool IncludeLogs => LogsBox.IsChecked == true;

    private void UpdateSummary()
    {
        if (!IsLoaded)
            return;

        var description = DescriptionBox.Text.Trim();
        var log = IncludeLogs ? ReportSink.LogTail() : string.Empty;
        var diagnostics = IncludeLogs ? ReportSink.DiagnosticsText() : string.Empty;
        var shot = ScreenshotBox.IsChecked == true ? _image : null;
        var contact = ContactBox.Text.Trim();

        // The list and its closing note are translated too, not just the labels
        // above them: a sentence that says what leaves the PC is the reason the
        // card exists, and English-only consent text in a German window is the
        // worst place to leave a hole (2026-12-01).
        var lines = new List<string>
        {
            LocalizationService.Format("your description: {0} characters", description.Length),
            LocalizationService.Format("the build: {0} ({1})", ReportSink.Version,
                LocalizationService.T(MainWindow.IsDevBuild ? "dev build" : "beta build")),
            LocalizationService.Format("the platform and GPU: {0} · {1}",
                ReportSink.Platform, ReportSink.Gpu()),
            LocalizationService.T("the settings: this player's preferences, no paths"),
            IncludeLogs
                ? LocalizationService.Format("the log: {0} lines · diagnostics: {1} characters",
                    log.Split('\n').Length, diagnostics.Length)
                : LocalizationService.T("the log: not attached"),
            shot is null
                ? LocalizationService.T("the screenshot: not attached")
                : LocalizationService.Format("the screenshot: {0} KB", shot.Length / 1024),
            contact.Length == 0
                ? LocalizationService.T("how to reach you: not given")
                : LocalizationService.Format("how to reach you: {0} characters", contact.Length),
        };

        PayloadSummary.Text = string.Join("\n", lines.Select((line) => "· " + line))
            + (contact.Length == 0
                ? "\n\n" + LocalizationService.T(
                    "Nothing else is sent, and no account, key or address identifies you.")
                : "\n\n" + LocalizationService.T(
                    "Nothing else is sent. The contact line is the one thing here that can come back to you, and it is only used to answer this report."));
    }

    private void ShowStatus(string message, bool good)
    {
        StatusLine.Text = message;
        StatusLine.Foreground = (System.Windows.Media.Brush)FindResource(
            good ? "Accent2Brush" : "TextMutedBrush");
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_sending)
            return;

        var description = DescriptionBox.Text.Trim();
        if (description.Length < 8)
        {
            ShowStatus(LocalizationService.T("Please say what happened - a sentence is enough."), false);
            DescriptionBox.Focus();
            return;
        }

        _sending = true;
        SendButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        ShowStatus(LocalizationService.T("Sending…"), true);

        try
        {
            var settingsJson = ReportSink.SettingsJson(_settings);
            var payload = ReportSink.Payload(
                description,
                ReportSink.Version,
                MainWindow.IsDevBuild,
                ReportSink.Platform,
                ReportSink.Gpu(),
                settingsJson,
                IncludeLogs ? ReportSink.LogTail() : string.Empty,
                IncludeLogs ? ReportSink.DiagnosticsText() : string.Empty,
                ScreenshotBox.IsChecked == true ? _image : null,
                ContactBox.Text.Trim());

            var result = await ReportSink.SendAsync(payload);
            if (result.Ok)
            {
                AppLog.Write($"report: sent {result.Id} ({payload.Length} chars)");
                SendButton.Visibility = Visibility.Collapsed;
                CopyButton.Visibility = Visibility.Collapsed;
                CancelButton.Content = LocalizationService.T("Close");
                CancelButton.IsEnabled = true;
                ScreenshotBox.IsEnabled = false;
                LogsBox.IsEnabled = false;
                ContactBox.IsReadOnly = true;
                DescriptionBox.IsReadOnly = true;
                ShowStatus(string.IsNullOrEmpty(result.Id)
                    ? result.Message
                    : LocalizationService.Format("{0} Your report is #{1}.", result.Message, result.Id), true);
                return;
            }

            AppLog.Write("report: not sent - " + result.Message);
            ShowStatus(LocalizationService.Format(
                "{0} You can copy the details below and paste them in the community server.",
                result.Message), false);
            CopyButton.Visibility = Visibility.Visible;
        }
        finally
        {
            _sending = false;
            if (SendButton.Visibility == Visibility.Visible)
            {
                SendButton.IsEnabled = true;
                CancelButton.IsEnabled = true;
            }
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(CommunityLinks.Report(MainWindow.IsDevBuild));
            AppLog.Write("report: details copied for a manual report");
            ShowStatus(LocalizationService.T(
                "Copied. Paste it into the community server's support channel."), true);
        }
        catch (Exception ex)
        {
            AppLog.Write("report: clipboard failed - " + ex.Message);
            ShowStatus(LocalizationService.T("Could not reach the clipboard."), false);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_sending)
        {
            e.Handled = true;
            RequestClose();
            return;
        }

        // One place for paste: with an image and no text on the clipboard this
        // attaches it, whatever has focus; with text it falls through to the box.
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && TryAttachFromClipboard())
            e.Handled = true;
    }

    /// <summary>The summary under its own word, open and shut by the same press.</summary>
    private void PayloadToggle_Click(object sender, RoutedEventArgs e)
    {
        var open = PayloadSummary.Visibility != Visibility.Visible;
        PayloadSummary.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        PayloadToggleText.Text = LocalizationService.T(
            (open ? "\u25BE" : "\u25B8") + " What will be sent");
    }

    /// <summary>
    /// Every close leaves through here - Cancel, Close, Esc, the title row's X and
    /// the player taking the card down when it is clicked - so the card sinks and
    /// fades the way the calibration and appearance cards do, instead of vanishing
    /// off a film that is still playing (0.60.83).
    /// </summary>
    private async void RequestClose()
    {
        if (_closing || _sending)
            return;

        _closing = true;
        await UiFx.FadeOutWindow(this, 160, 0.97, 8);

        // Off the Closing event's own stack: with motion turned off the fade
        // completes synchronously, and closing from inside the handler that has
        // just cancelled the close throws.
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal,
            new Action(Close));
    }

    /// <summary>
    /// A close that did not come from a control - Alt+F4, or the player dismissing
    /// the card - becomes the same fade, so nothing disappears mid-ramp.
    /// </summary>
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
            // The button came up between the press and the move: nothing to drag.
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => RequestClose();
}
