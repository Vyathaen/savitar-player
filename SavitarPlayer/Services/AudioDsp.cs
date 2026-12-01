using System.Globalization;
using System.IO;

namespace SavitarPlayer.Services;

/// <summary>
/// Builds the mpv/libavfilter audio chain from the Audio tab settings.
///
/// The chain is deliberately a single lavfi graph: ffmpeg filters need to see
/// each other in a fixed order, and one graph keeps mpv's filter parser from
/// splitting on the commas inside each filter's options. The graph is applied
/// as <c>lavfi=[...]</c> through mpv's <c>af</c> property, both at launch and
/// after a setting changes.
/// </summary>
public static class AudioDsp
{
    /// <summary>Ten fixed one-third-octave-ish bands used by the EQ card.</summary>
    public static readonly (string Label, double Frequency)[] EqBands =
    [
        ("31", 31),
        ("62", 62),
        ("125", 125),
        ("250", 250),
        ("500", 500),
        ("1k", 1000),
        ("2k", 2000),
        ("4k", 4000),
        ("8k", 8000),
        ("16k", 16000)
    ];

    public static readonly string[] EqPresets = ["Flat", "Cinema", "Dialogue", "Bass Boost", "Custom"];

    /// <summary>Most channels the per-speaker EQ can address: a 7.1 layout.</summary>
    public const int MaxChannels = 8;

    /// <summary>
    /// The layout the speaker selector offers when no file has declared one -
    /// nothing is open, or the open's probe ran before mpv had an audio chain.
    /// Stereo, because that is what Left and Right always exist in: a pick made
    /// here still addresses the same speakers in a 5.1 or 7.1 file (c0 is FL,
    /// c1 is FR in every one), and the list rebuilds on the file's own count.
    /// </summary>
    public const int DefaultLayoutChannels = 2;

    /// <summary>
    /// The channel count the selector should show for a file's count: the file's
    /// own when it has one, the stereo default when it does not. Zero is not a
    /// layout, and it is what made the selector a one-item list (2026-12-01).
    /// </summary>
    public static int LayoutChannels(int channels)
        => channels > 0 ? Math.Clamp(channels, 1, MaxChannels) : DefaultLayoutChannels;

    /// <summary>
    /// The whole mix. Every other EQ target is one speaker, keyed <c>cN</c> with
    /// N the channel index in ffmpeg's own order (stereo L=0 R=1, 5.1 adds
    /// C=2, LFE=3, BL=4, BR=5, 7.1 adds SL=6, SR=7).
    /// </summary>
    public const string AllTarget = "All";

    public static string ChannelTarget(int channel)
        => "c" + channel.ToString(CultureInfo.InvariantCulture);

    /// <summary>Channel index behind a target key, or -1 for the whole mix.</summary>
    public static int ParseChannel(string? target)
    {
        if (string.IsNullOrEmpty(target) || target.Length < 2 ||
            (target[0] != 'c' && target[0] != 'C'))
            return -1;

        return int.TryParse(target.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture,
                   out var channel) && channel < MaxChannels
            ? channel
            : -1;
    }

    public static string NormalizeTarget(string? target)
    {
        var channel = ParseChannel(target);
        return channel >= 0 ? ChannelTarget(channel) : AllTarget;
    }

    /// <summary>
    /// Speaker names in ffmpeg's channel order for a layout. The order is the
    /// layout's, not a fixed table: stereo is Left/Right, 5.1 puts the centre
    /// third and the LFE fourth, 7.1 then adds the side pair.
    /// </summary>
    public static string[] ChannelNames(int channels) => channels switch
    {
        1 => ["Mono"],
        2 => ["Left", "Right"],
        6 => ["Front left", "Front right", "Centre", "LFE", "Back left", "Back right"],
        8 => ["Front left", "Front right", "Centre", "LFE", "Back left", "Back right", "Side left", "Side right"],
        _ => NumberedChannels(channels)
    };

    public static string[] ChannelShortNames(int channels) => channels switch
    {
        1 => ["M"],
        2 => ["L", "R"],
        6 => ["FL", "FR", "FC", "LFE", "BL", "BR"],
        8 => ["FL", "FR", "FC", "LFE", "BL", "BR", "SL", "SR"],
        _ => NumberedChannels(channels).Select(name => name.Replace("Channel ", "C")).ToArray()
    };

    private static string[] NumberedChannels(int channels)
        => Enumerable.Range(0, Math.Clamp(channels, 0, MaxChannels))
            .Select(index => "Channel " + (index + 1).ToString(CultureInfo.InvariantCulture))
            .ToArray();

    public const string BitstreamCodecs = "ac3,eac3,truehd,dts,dts-hd";

    /// <summary>
    /// The stereo matrix behind Dialogue boost, as an ffmpeg <c>pan</c> filter.
    /// Channels are addressed by index in ffmpeg's own order, which avoids
    /// naming a layout: 5.1 is FL FR FC LFE BL BR and 7.1 adds SL SR.
    ///
    /// Centre is at 1.0 where mpv's default downmix puts it at 0.707 (one
    /// weighting of −3 dB), so FC is 3.0 dB louder relative to the screen
    /// channels; the surrounds stay at 0.707 and LFE is dropped, as it is in
    /// mpv's matrix. Empty for a source with no centre channel, where there is
    /// nothing to lift.
    /// </summary>
    public static string DialogueBoostFilter(int channels) => channels switch
    {
        6 => "pan=stereo|c0=c0+0.707*c4+1*c2|c1=c1+0.707*c5+1*c2",
        8 => "pan=stereo|c0=c0+0.707*c4+0.707*c6+1*c2|c1=c1+0.707*c5+0.707*c7+1*c2",
        _ => string.Empty
    };

    public static string SofaPath => Path.Combine(
        AppContext.BaseDirectory, "Assets", "HRTF", "MIT_KEMAR_normal_pinna.sofa");

    /// <summary>
    /// mpv runs with its own directory as the working directory. A relative
    /// path keeps the drive colon out of the lavfi option value, where ffmpeg
    /// would otherwise split <c>C:</c> as the next option separator.
    /// </summary>
    private const string SofaFilterPath = "../Assets/HRTF/MIT_KEMAR_normal_pinna.sofa";

    public static double[] PresetGains(string preset) => preset switch
    {
        "Cinema" => [3.5, 2.5, 1.0, 0.0, -1.0, 0.0, 1.5, 2.5, 3.0, 2.0],
        // Replaces the removed Dialogue Boost card, and deliberately stronger
        // than it was: presence at 1-4 kHz, with the 125-250 Hz mud cut so the
        // lift reads as clarity instead of volume.
        "Dialogue" => [-4.0, -3.0, -1.5, 0.0, 2.5, 4.5, 5.0, 4.0, 1.5, -1.5],
        "Bass Boost" => [7.0, 6.0, 4.5, 2.5, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0],
        _ => new double[EqBands.Length]
    };

    /// <summary>
    /// The preset a curve came from. Presets are not stored per speaker: a
    /// curve that no longer matches one of them is simply Custom, so two
    /// speakers with the same gains cannot disagree about which preset they are.
    /// </summary>
    public static string PresetFor(double[] curve)
    {
        foreach (var preset in new[] { "Flat", "Cinema", "Dialogue", "Bass Boost" })
        {
            var gains = PresetGains(preset);
            var matches = true;
            for (var i = 0; i < EqBands.Length; i++)
            {
                if (Math.Abs(gains[i] - curve[i]) > 0.05)
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
                return preset;
        }

        return "Custom";
    }

    public static bool HasProcessing(AppSettings settings, int channels)
    {
        if (settings.AudioBitstream)
            return false;

        if (settings.AudioNightMode ||
            settings.AudioSpatializer ||
            settings.AudioLoudnessNormalization ||
            settings.AudioPeakLimiter ||
            settings.AudioDialogueBoost)
            return true;

        if (IsFlat(Curve(settings, AllTarget)) == false)
            return true;

        for (var channel = 0; channel < Math.Clamp(channels, 0, MaxChannels); channel++)
        {
            if (IsFlat(Curve(settings, ChannelTarget(channel))) == false)
                return true;
        }

        return false;
    }

    public static bool IsFlat(double[] curve)
        => !curve.Any(gain => Math.Abs(gain) > 0.01);

    /// <summary>
    /// Whether the whole-mix curve is in force and there is at least one speaker
    /// curve it is therefore keeping quiet - the one case the card has to say
    /// something about, because those sliders still edit a curve nothing is
    /// playing (2026-12-01).
    /// </summary>
    public static bool AllOverridesSpeakers(AppSettings settings)
    {
        if (IsFlat(Curve(settings, AllTarget)))
            return false;

        for (var channel = 0; channel < MaxChannels; channel++)
        {
            if (!IsFlat(Curve(settings, ChannelTarget(channel))))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The lavfi graph without the surrounding <c>lavfi=[...]</c>. Empty when
    /// every processor is off (or bitstream is on, where mpv bypasses PCM
    /// filtering entirely).
    /// </summary>
    public static string BuildGraph(AppSettings settings, int channels)
    {
        if (settings.AudioBitstream)
            return string.Empty;

        var filters = new List<string>();

        if (settings.AudioNightMode)
        {
            // Peak-only compression: no make-up gain, so nothing gets louder.
            // Dialogue sits below the threshold and passes untouched; explosions
            // and gunshots sit above it and come down.
            // Bench (bench/audio-dsp.py, 1 kHz tones, overall RMS in -> out):
            // -9.01 -> -20.28 (peak, -11.3 dB), -23.01 -> -24.08 (dialogue-level,
            // -1.1 dB), -37.01 -> -37.01 (quiet, unchanged).
            filters.Add(
                "acompressor=threshold=-20dB:ratio=6:attack=10:release=300:knee=4");
        }

        // Whole-mix curve first (a plain equalizer applies to every channel),
        // then one curve per speaker. A centre-only lift is a curve on the
        // centre speaker, which is what the removed Dialogue Boost card was.
        //
        // All speakers *overrides* the per-speaker curves while it has bands
        // set (2026-12-01): stacking both meant a speaker curve rode on top of
        // the whole-mix one - 12 dB of cut plus 12 dB of boost could cancel in
        // the card and still be two filters deep in the chain, and the reader
        // had no way to hear one without the other. The per-speaker curves are
        // kept on disk, so clearing All brings them back untouched.
        var all = Curve(settings, AllTarget);
        var allSet = !IsFlat(all);
        for (var i = 0; i < EqBands.Length && i < all.Length; i++)
        {
            var gain = all[i];
            if (Math.Abs(gain) < 0.01)
                continue;
            filters.Add(
                $"equalizer=f={Num(EqBands[i].Frequency)}:t=q:w=1.41:g={Num(gain)}");
        }

        // anequalizer addresses channels by index and takes widths in Hz, so the
        // EQ's Q 1.41 becomes f / 1.41. The entries contain spaces, which is why
        // the whole option value is single-quoted. One filter carries every
        // speaker's bands.
        var entries = new List<string>();
        for (var channel = 0; allSet == false && channel < Math.Clamp(channels, 0, MaxChannels); channel++)
        {
            var curve = Curve(settings, ChannelTarget(channel));
            if (IsFlat(curve))
                continue;

            for (var i = 0; i < EqBands.Length; i++)
            {
                if (Math.Abs(curve[i]) < 0.01)
                    continue;
                var frequency = EqBands[i].Frequency;
                var width = Math.Max(20, Math.Round(frequency / 1.41));
                entries.Add(
                    $"c{channel} f={Num(frequency)} w={Num(width)} g={Num(curve[i])}");
            }
        }

        if (entries.Count > 0)
            filters.Add("anequalizer='" + string.Join("|", entries) + "'");

        if (settings.AudioSpatializer)
        {
            // SOFA HRIR rendering needs a real multichannel layout. Stereo gets
            // the crossfeed below, which is the useful half on headphones.
            if (channels >= 6 && File.Exists(SofaPath))
                filters.Add($"sofalizer=sofa={SofaFilterPath}:gain=6");
            filters.Add("bs2b");
        }

        // Downmix last of the level stages: the EQ above addresses the file's
        // own speakers (the centre curve must hit FC before it is folded in),
        // and the loudness/limiter stages below then work on the stereo result.
        if (settings.AudioDialogueBoost)
        {
            var boost = DialogueBoostFilter(channels);
            if (boost.Length > 0)
                filters.Add(boost);
        }

        if (settings.AudioLoudnessNormalization)
            filters.Add("loudnorm=I=-18:TP=-1.5:LRA=11");

        if (settings.AudioPeakLimiter)
            filters.Add("alimiter=limit=0.891:level=false:latency=true");

        return string.Join(",", filters);
    }

    /// <summary>
    /// One target's ten gains, repaired to the right length in place so a short
    /// or missing array from settings.json cannot drop a band.
    /// </summary>
    public static double[] Curve(AppSettings settings, string target)
    {
        var channel = ParseChannel(target);
        if (channel < 0)
        {
            settings.AudioEqBands = Repair(settings.AudioEqBands);
            return settings.AudioEqBands;
        }

        var curves = settings.AudioEqChannelBands;
        if (curves is null || curves.Length < MaxChannels)
        {
            var grown = new double[MaxChannels][];
            if (curves is not null)
                Array.Copy(curves, grown, Math.Min(curves.Length, grown.Length));
            curves = grown;
            settings.AudioEqChannelBands = curves;
        }

        curves[channel] = Repair(curves[channel]);
        return curves[channel];
    }

    /// <summary>
    /// Zeroes every speaker curve. A preset chosen on "All speakers" means the
    /// whole mix, so it replaces whatever was set per speaker; this is how.
    /// </summary>
    public static void ClearChannelCurves(AppSettings settings)
    {
        for (var channel = 0; channel < MaxChannels; channel++)
            Array.Clear(Curve(settings, ChannelTarget(channel)));
    }

    private static double[] Repair(double[]? bands)
    {
        if (bands is not null && bands.Length == EqBands.Length)
            return bands;

        var copy = new double[EqBands.Length];
        if (bands is not null)
            Array.Copy(bands, copy, Math.Min(bands.Length, copy.Length));
        return copy;
    }

    public static string NormalizePreset(string? preset)
        => EqPresets.FirstOrDefault(
               value => string.Equals(value, preset, StringComparison.OrdinalIgnoreCase))
           ?? "Flat";

    private static string Num(double value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);
}
