using System.Windows;
using System.Windows.Controls;

namespace SavitarPlayer;

/// <summary>
/// Automatic subtitles and translation: the speech card, hosted by the subtitle
/// flyout behind the bottom-right button.
///
/// Like <see cref="SidebarView"/> it owns nothing but its own controls - every
/// click is re-raised as an event, because the state behind it (engine, pack,
/// language, transcription) belongs to <see cref="MainWindow"/>.
/// </summary>
public partial class SubtitlesCard : UserControl
{
    public SubtitlesCard() => InitializeComponent();

    /// <summary>Off/On, a tier chip or the download button - the parameter says which.</summary>
    public event RoutedEventHandler? AsrRequested;

    /// <summary>The target language the transcript is translated into.</summary>
    public event SelectionChangedEventHandler? AsrLanguageChanged;

    private void Asr_Click(object sender, RoutedEventArgs e)
        => AsrRequested?.Invoke(sender, e);

    private void AsrLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => AsrLanguageChanged?.Invoke(sender, e);
}
