using System.IO;

namespace SavitarPlayer.Services;

/// <summary>
/// One stop on the first-launch tour: the line the voice reads, the caption
/// the window draws beside the arrow, and the clip that line was recorded to.
/// The element a stop points at is resolved by the window (<c>TourStop</c>), so
/// this copy has no window in it and the test runner can hold it to its budget
/// on its own (0.60.49).
/// </summary>
/// <param name="Key">The stop's identity, and what the window maps to a control.</param>
/// <param name="Clip">The narration file's stem under Assets\Tour (0.60.52).</param>
/// <param name="Title">The caption's heading.</param>
/// <param name="Note">The one line that says what the control is for.</param>
/// <param name="Narration">The line the voice says - and the subtitle under the
/// heading, so a viewer with no sound reads exactly what is spoken.</param>
public sealed record TourStep(string Key, string Clip, string Title, string Note, string Narration);

/// <summary>
/// What the tour says, and how long that takes.
///
/// The guide grew with the sidebar: one stop for every card worth pointing at,
/// because the sidebar is where the picture is actually decided (0.60.52), the
/// title bar's tip, community and bug report buttons after the watch party
/// (2026-11-30), and twenty-one stops in all. It is held to 55-90 seconds, which
/// is a word budget, not a feeling: the recorded voice reads about 2.9 words a
/// second, so the ~260 words below are ~90 s spoken, and the same figure paces
/// the captions on a machine with no clip and no voice.
/// </summary>
public static class TourScript
{
    /// <summary>Words per second the recorded narration reads at, measured on
    /// 2026-11-26 from the fifteen shipped clips: 215 words over 72.5 s of
    /// speech, silence trimmed. It paces the silent fallback and is the budget
    /// the copy is checked against.</summary>
    public const double WordsPerSecond = 2.9;

    public const double MinSeconds = 55;
    public const double MaxSeconds = 90;

    /// <summary>The folder under the app's assets that holds the narration.</summary>
    public const string ClipFolder = "Tour";

    /// <summary>The stops, in the order they are shown. The first is always the
    /// greeting; the keys are what the window maps to a control.</summary>
    public static IReadOnlyList<TourStep> Steps { get; } = new[]
    {
        new TourStep(
            "welcome",
            "01-welcome",
            "Welcome to Savitar Player",
            "A short tour - press Esc any time to skip",
            "Welcome to Savitar Player, a player built to make high frame rate, " +
            "high resolution video feel effortless. Press Escape at any time to skip."),
        new TourStep(
            "sidebar",
            "02-sidebar",
            "The sidebar",
            "Every setting, in one column",
            "The sidebar holds every setting. Let me walk you through it."),
        new TourStep(
            "enhancement",
            "03-enhancement",
            "Image Enhancement",
            "ArtCNN super-resolution, on whenever a film is upscaled",
            "Image Enhancement switches itself on with upscaling, rebuilding the " +
            "detail a lower resolution video never had."),
        new TourStep(
            "frame-generation",
            "04-frame-generation",
            "Frame Generation",
            "Performance or Quality, at 2x to 4x the source rate",
            "Frame Generation raises the frame rate, for motion your display can " +
            "actually show."),
        new TourStep(
            "hdr",
            "05-hdr",
            "HDR Correction",
            "Per-scene tone mapping, tuned to this panel",
            "HDR Correction maps an HDR film onto your panel, keeping the highlights " +
            "and the shadows."),
        new TourStep(
            "deband",
            "06-deband",
            "Debanding",
            "Smooth gradients, no synthetic grain",
            "Debanding smooths the steps you would otherwise see in a gradient, like " +
            "a night sky."),
        new TourStep(
            "low-power",
            "07-low-power",
            "Low Power Mode",
            "The lightest picture, when the machine needs the headroom",
            "Low Power Mode drops the heavy processing when the machine needs the " +
            "headroom."),
        new TourStep(
            "audio-sync",
            "08-audio-sync",
            "Audio Sync",
            "Track, delay and automatic alignment",
            "Audio Sync holds the sound to the picture, and nudges it when the two " +
            "drift apart."),
        new TourStep(
            "level",
            "09-level",
            "Level",
            "EBU R128 loudness and a peak limiter",
            "Level holds loudness and peaks."),
        new TourStep(
            "output",
            "10-output",
            "Output",
            "HDMI bitstream, exclusive mode and the device",
            "Output sends the sound to your receiver, or a device you pick."),
        new TourStep(
            "night-mode",
            "11-night-mode",
            "Night Mode",
            "Evens out explosions against quiet dialogue",
            "Night Mode evens out loud effects."),
        new TourStep(
            "dialogue",
            "12-dialogue",
            "Dialogue Boost",
            "Downmixes to stereo and lifts the centre channel",
            "Dialogue Boost lifts speech."),
        new TourStep(
            "spatializer",
            "13-spatializer",
            "Headphone Spatializer",
            "Virtual surround for a pair of headphones",
            "Headphone Spatializer turns headphones into surround."),
        new TourStep(
            "picture",
            "14-picture",
            "Play a film",
            "Drop a video here, or click Open file",
            "Drop a film here, and it plays with the right settings."),
        new TourStep(
            "transport",
            "15-transport",
            "Playback",
            "Play and seek - the scissors sits at the end of the bar",
            "The bar plays and seeks through the film."),
        new TourStep(
            "trim",
            "16-trim",
            "Trim mode",
            "C or the scissors, then drag the handles and press Export Clip",
            "Trim mode: press C, drag either handle to mark the clip, then " +
            "Export Clip writes it out."),
        new TourStep(
            "dropped-frames",
            "17-dropped-frames",
            "Dropped frames",
            "Names the cause and the setting that fixes it, while you watch",
            "If frames start dropping, this box names the cause and the setting to " +
            "fix it."),
        new TourStep(
            "subtitles",
            "18-subtitles",
            "Subtitles and speech",
            "Automatic speech recognition, or a track you load",
            "Subtitles: load a track, or let automatic speech recognition write " +
            "them and translate the dialogue."),
        new TourStep(
            "share",
            "19-share",
            "Watch party",
            "No file needed on the other PC",
            "Watch party plays the same film on another PC on your network."),
        new TourStep(
            "community",
            "20-community",
            "Support and community",
            "The heart is the tip - the Discord icon opens the server, the bug icon sends a report",
            "Tip the heart to fund development; Discord opens our server; the bug " +
            "icon reports."),
        new TourStep(
            "outro",
            "21-outro",
            "Enjoy the show",
            "Every setting you saw is one click away",
            "Savitar Player, built so every film looks its best. Enjoy the show.")
    };

    public static int WordCount => Steps.Sum(step => Words(step.Narration));

    /// <summary>How long the whole guide takes to read aloud, in seconds.</summary>
    public static double Seconds => WordCount / WordsPerSecond;

    public static int Words(string text)
        => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>The English recording of a stop, next to the app.</summary>
    public static string ClipPath(TourStep step)
        => Path.Combine(AppContext.BaseDirectory, "Assets", ClipFolder, step.Clip + ".wav");

    /// <summary>
    /// The clip a stop's line is read from in an interface language, or null when
    /// that language has no recording: the tour is then captions only. An English
    /// voice under another language's text reads as two languages at once, which is
    /// worse than silence - the caption already carries the line (2026-11-28).
    /// </summary>
    public static string? NarrationClip(TourStep step, string? language)
    {
        var set = NarrationSet(language);
        if (set is null)
            return null;

        if (set == "en")
            return ClipPath(step);

        var localized = Path.Combine(AppContext.BaseDirectory, "Assets", ClipFolder, set, step.Clip + ".wav");
        return File.Exists(localized) ? localized : null;
    }

    /// <summary>
    /// The set the narration is played from: English plays the clips beside the app,
    /// a voiced interface language plays its own folder, and any other language has
    /// none - the tour runs silent, paced by the captions. Null is what the log line
    /// names, so "clips none" is an honest answer rather than a borrowed set.
    /// </summary>
    public static string? NarrationSet(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || language.Equals("en", StringComparison.OrdinalIgnoreCase))
            return "en";

        return Directory.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", ClipFolder, language))
            ? language
            : null;
    }

    /// <summary>How long one stop holds the screen when nothing is speaking:
    /// its own reading time plus a beat to look at the arrow.</summary>
    public static double ReadSeconds(TourStep step)
        => Math.Max(1.8, Words(step.Narration) / WordsPerSecond + 0.7);
}
