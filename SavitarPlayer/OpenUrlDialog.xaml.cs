using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SavitarPlayer.Services;

namespace SavitarPlayer;

/// <summary>
/// The Open URL card. It carries one field and an accept, and it refuses anything
/// that is not a stream address: <see cref="MediaFormats.IsNetworkUrl"/> keeps the
/// schemes mpv's demuxers open, and <see cref="MediaFormats.IsPageLink"/> catches a
/// video site's watch page, which is HTML rather than media - mpv would end the file
/// with its generic "unknown error", so the card says what the link is instead.
/// Nothing here adds request headers, cookies, DRM keys or a proxy, and no address is
/// ever extracted from a page - the user pastes an address and the player opens that
/// address.
/// </summary>
public partial class OpenUrlDialog : Window
{
    public OpenUrlDialog()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            UiTranslator.Apply(this);
            UrlBox.Focus();
        };
    }

    /// <summary>The link the user accepted, or null when the card was dismissed.</summary>
    public string? Url { get; private set; }

    // The window has no caption bar of its own, so its title row moves it.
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

    private void Accept_Click(object sender, RoutedEventArgs e) => Accept();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        Close();
    }

    private void UrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                Accept();
                break;
            case Key.Escape:
                e.Handled = true;
                Close();
                break;
        }
    }

    private void UrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        PageLinkText.Visibility = Visibility.Collapsed;
    }

    private void Accept()
    {
        var url = UrlBox.Text.Trim();
        if (url.Length == 0)
        {
            UrlBox.Focus();
            return;
        }

        // A watch page passes the scheme test but is not a stream: mpv would fetch
        // HTML and fail with its generic "unknown error". Saying which link this is
        // here is the whole guard - nothing is extracted from the page.
        var page = MediaFormats.IsPageLink(url);
        if (page || !MediaFormats.IsNetworkUrl(url))
        {
            PageLinkText.Visibility = page ? Visibility.Visible : Visibility.Collapsed;
            ErrorText.Visibility = page ? Visibility.Collapsed : Visibility.Visible;
            UrlBox.Focus();
            return;
        }

        Url = url;
        Close();
    }
}
