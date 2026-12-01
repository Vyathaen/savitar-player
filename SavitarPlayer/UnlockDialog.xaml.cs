using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SavitarPlayer.Services;

namespace SavitarPlayer;

/// <summary>
/// The paywall card (Release plan section 3). It is opened by whichever locked
/// feature was asked for - Export today - so the feature explains itself instead
/// of failing halfway through a job.
///
/// It says what the add-on is, what it costs in commitments (one payment, the
/// 14-day hold that is also the withdrawal period) and who sells it, and it
/// offers one field: a key, pasted from the email, checked here by
/// <see cref="Entitlement"/> with no network call. A key that verifies is
/// reported to the window that owns the card, which is what writes it to the
/// settings file.
///
/// What it must not say: a price (the checkout's total governs), "instant
/// delivery" (there is a hold), "free trial", or anything calling the free tier
/// temporary. The seller name and the two addresses are empty until the merchant
/// of record and the published pages exist, and each line that needs one hides
/// itself rather than printing a placeholder at a buyer.
/// </summary>
public partial class UnlockDialog : Window
{
    /// <summary>The trading name that appears on the buyer's contract. Empty
    /// until the merchant of record is chosen; the "Sold by ..." line is hidden
    /// until then.</summary>
    public const string SellerName = "";

    /// <summary>The merchant's checkout. Buy opens the system browser here -
    /// no embedded web view - and the button is hidden while this is empty.</summary>
    public const string CheckoutUrl = "";

    /// <summary>The published withdrawal page (docs/store/withdrawal).</summary>
    public const string WithdrawalUrl = "";

    /// <summary>The buyer's route when the key never arrives: the merchant's
    /// support, not ours.</summary>
    public const string SupportUrl = "";

    public UnlockDialog()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            // Addresses first, then translation: a pack that carries these lines
            // wins over the English assembled here.
            ShowAddresses();
            UiTranslator.Apply(this);
        };
    }

    /// <summary>
    /// A key that verified against the public key compiled into this build, with
    /// the licence it carries. The owner writes both to disk; the card itself
    /// reads nothing, and it verifies the key exactly once - <see
    /// cref="Entitlement.Accept"/> is handed that same result rather than the
    /// text, so a second check cannot disagree with what the buyer was shown.
    /// </summary>
    public event Action<string, Licence>? Unlocked;

    private void ShowAddresses()
    {
        var seller = SellerName.Trim();
        if (seller.Length == 0)
        {
            SellerText.Visibility = Visibility.Collapsed;
        }
        else
        {
            SellerText.Text = string.Format(
                "Sold by {0}. Licence for one person, on the computers they use.", seller);
            SellerText.Visibility = Visibility.Visible;
        }

        BuyButton.Visibility = Show(CheckoutUrl);
        RefundLink.Visibility = Show(SupportUrl);
        TermsLink.Visibility = Show(WithdrawalUrl);

        static Visibility Show(string address) =>
            address.Trim().Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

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

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        Close();
    }

    private void Buy_Click(object sender, RoutedEventArgs e) => OpenAddress(CheckoutUrl);

    private void Refund_Click(object sender, MouseButtonEventArgs e) => OpenAddress(SupportUrl);

    private void Terms_Click(object sender, MouseButtonEventArgs e) => OpenAddress(WithdrawalUrl);

    /// <summary>The system browser, always: the checkout and the contract pages
    /// are not something this player draws or keeps a session for.</summary>
    private static void OpenAddress(string address)
    {
        if (address.Trim().Length == 0)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AppLog.Write($"licence: could not open {address} ({error.Message})");
        }
    }

    /// <summary>"Enter a key" swaps the offer for the field. The offer is not
    /// repeated anywhere else on the card, so coming back is one Cancel.</summary>
    private void EnterKey_Click(object sender, RoutedEventArgs e)
    {
        BulletsPanel.Visibility = Visibility.Collapsed;
        HoldText.Visibility = Visibility.Collapsed;
        OfferButtons.Visibility = Visibility.Collapsed;
        KeyPanel.Visibility = Visibility.Visible;
        EntryButtons.Visibility = Visibility.Visible;
        KeyBox.Focus();
    }

    private void KeyCancel_Click(object sender, RoutedEventArgs e)
    {
        BulletsPanel.Visibility = Visibility.Visible;
        HoldText.Visibility = Visibility.Visible;
        KeyPanel.Visibility = Visibility.Collapsed;
        EntryButtons.Visibility = Visibility.Collapsed;
        OfferButtons.Visibility = Visibility.Visible;
        KeyError.Visibility = Visibility.Collapsed;
    }

    private void Unlock_Click(object sender, RoutedEventArgs e) => TryUnlock();

    private void KeyBox_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                TryUnlock();
                break;
            case Key.Escape:
                e.Handled = true;
                Close();
                break;
        }
    }

    // An edited key is a new attempt: the old verdict goes with the old text.
    private void KeyBox_TextChanged(object sender, TextChangedEventArgs e) =>
        KeyError.Visibility = Visibility.Collapsed;

    private void TryUnlock()
    {
        var key = Entitlement.Normalise(KeyBox.Text);
        if (key.Length == 0)
        {
            KeyBox.Focus();
            return;
        }

        // One check for this paste. The licence it returns is what the player
        // remembers and what the window is told to store, so the card, the log
        // and the next launch all describe the same verification.
        var licence = Entitlement.Verify(key, Entitlement.PublicKeyBase64);
        if (licence is null)
        {
            KeyError.Visibility = Visibility.Visible;
            KeySuccess.Visibility = Visibility.Collapsed;
            KeyBox.Focus();
            KeyBox.SelectAll();
            return;
        }

        Entitlement.Accept(licence);
        Unlocked?.Invoke(key, licence);

        KeyBox.IsReadOnly = true;
        KeyError.Visibility = Visibility.Collapsed;
        KeySuccess.Visibility = Visibility.Visible;
        EntryButtons.Visibility = Visibility.Collapsed;
        FinishedButtons.Visibility = Visibility.Visible;
    }
}
