using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SavitarPlayer.Services;

/// <summary>One subtitle cue: when it appears, when it leaves, and its text.</summary>
public readonly record struct AsrCue(double Start, double End, string Text);

/// <summary>One recognised word, with the times the engine's aligner measured.</summary>
public readonly record struct AsrWord(double Start, double End, string Text);

/// <summary>
/// Turns a speech recogniser's segments into subtitle cues.
///
/// An automatic transcript arrives as long segments - ten or twelve seconds of
/// speech in one block - because that is how the recogniser chunks audio, not
/// because that is how a subtitle reads. This is the rule set that reshapes one
/// segment into cues: one idea per cue, at most two lines of at most
/// <see cref="MaxLineChars"/> characters, times distributed by length so a cue
/// does not outlive the words it belongs to.
/// </summary>
public static class AsrCueRules
{
    /// <summary>Characters that fit one subtitle line at the shipped scale.</summary>
    public const int MaxLineChars = 42;

    /// <summary>Characters in one cue, over its two lines.</summary>
    public const int MaxCueChars = MaxLineChars * 2;

    /// <summary>
    /// Shortest a cue is allowed to be. Below this a cue is a flash rather than
    /// a subtitle, so the splitter merges instead of cutting.
    /// </summary>
    public const double MinCueSeconds = 0.8;

    /// <summary>
    /// Longest a single cue is allowed to be. A talking head with no punctuation
    /// would otherwise hold one cue for eight seconds.
    /// </summary>
    public const double MaxCueSeconds = 7.0;

    /// <summary>Collapses runs of whitespace, so a wrapped segment reads as one line.</summary>
    public static string Normalize(string? text) =>
        string.Join(' ', (text ?? string.Empty).Split(
            new[] { ' ', '\t', '\r', '\n', '\u00a0' }, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// The recogniser's own non-speech notes - <c>(dramatic music)</c>,
    /// <c>[MUSIC]</c>, <c>♪ ... ♪</c> - taken out of a line, leaving the words
    /// around them. A segment that was only a note has nothing left, which is
    /// how <see cref="Split"/> knows to drop it: a film's music cues are not
    /// subtitles, and a transcript of them puts a line on screen over every
    /// scene change that the film never said.
    ///
    /// Measured on the Avatar transcript the pass wrote on 2026-12-01: 800 of
    /// 3,239 cues (25 %) were annotation-only, and they are the ones that read
    /// as a flicker because they appear and go between the spoken lines.
    /// </summary>
    public static string Speech(string? text) =>
        Normalize(Annotations.Replace(text ?? string.Empty, " "));

    private static readonly Regex Annotations = new(
        @"\([^)]*\)|\[[^\]]*\]|♪[^♪]*♪",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Adds a cue, trimming the one before it so two cues are never on screen at
    /// once. A recogniser can end a segment after the next one starts, and an
    /// overlapping pair draws both lines for a moment before one goes, which
    /// reads as the subtitle flickering.
    /// </summary>
    public static void Append(List<AsrCue> cues, AsrCue cue)
    {
        if (cues.Count > 0)
        {
            var last = cues[^1];
            if (cue.Start > last.Start && cue.Start < last.End)
                cues[^1] = last with { End = Math.Max(last.Start + 0.1, cue.Start) };
        }

        cues.Add(cue);
    }

    /// <summary>
    /// A segment into cues timed by its words, instead of spread across the
    /// segment's own window.
    ///
    /// The recogniser's segment can begin in the silence or the music before its
    /// speech, and splitting proportionally hands that whole window to the first
    /// cue. Measured against the film's own track, 121 of 1,386 cues started
    /// more than three seconds early, the worst by 22.7 s; timing each cue from
    /// its own first and last word took the early tail from 27 cues to 4 on a
    /// ten-minute slice, and the median from 0.70 s to 0.34 s
    /// (`docs/benchmarks/2026-12-01-subtitle-sync.md`).
    ///
    /// The chunking is <see cref="Chunk"/>'s - one idea per cue, two lines - so a
    /// segment makes the same cues either way and only their times differ. That
    /// is what lets <see cref="Retime"/> keep a translated track's text.
    /// </summary>
    public static IReadOnlyList<AsrCue> SplitAligned(IReadOnlyList<AsrWord> words)
    {
        if (words.Count == 0)
            return Array.Empty<AsrCue>();

        var spoken = Normalize(string.Join(' ', words.Select(word => word.Text)));
        var clean = Speech(spoken);
        if (clean.Length == 0)
            return Array.Empty<AsrCue>();

        // An annotation inside the segment changed the text the chunks were cut
        // from, so no chunk lines up with a word any more. Such a segment keeps
        // the plain split of its window rather than a guess.
        if (clean.Length != spoken.Length)
            return Split(words[0].Start, words[^1].End, spoken);

        var chunks = Chunk(clean);
        var cues = new List<AsrCue>(chunks.Count);
        var cursor = 0;
        foreach (var chunk in chunks)
        {
            var count = chunk.Split(new[] { ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
            if (count == 0 || cursor + count > words.Count)
                return Split(words[0].Start, words[^1].End, spoken);

            var start = Math.Max(0.0, words[cursor].Start);
            var end = Math.Max(start + MinCueSeconds, words[cursor + count - 1].End);
            cursor += count;
            cues.Add(new AsrCue(start, end, chunk));
        }

        return cues;
    }

    /// <summary>
    /// One recogniser segment into the cues a viewer reads. The cues together
    /// keep every word, start at <paramref name="start"/>, never run past
    /// <paramref name="end"/>, never overlap and are never shorter than
    /// <see cref="MinCueSeconds"/> unless the segment itself is.
    /// </summary>
    public static IReadOnlyList<AsrCue> Split(double start, double end, string? text)
    {
        var clean = Speech(text);
        if (clean.Length == 0)
            return Array.Empty<AsrCue>();

        if (end <= start)
            end = start + MinCueSeconds;

        var chunks = Chunk(clean).ToList();
        if (chunks.Count == 0)
            return new[] { new AsrCue(start, end, Wrap(clean)) };

        var span = end - start;
        chunks = MergeFlashes(chunks, span);

        var total = chunks.Sum(chunk => (double)chunk.Length);
        if (total <= 0)
            return new[] { new AsrCue(start, end, Wrap(clean)) };

        var durations = Allocate(chunks, span);
        var cues = new List<AsrCue>(chunks.Count);
        var cursor = start;
        for (var i = 0; i < chunks.Count; i++)
        {
            var cueEnd = i == chunks.Count - 1 ? end : Math.Min(end, cursor + durations[i]);
            if (cueEnd <= cursor)
                cueEnd = Math.Min(end, cursor + 0.05);
            cues.Add(new AsrCue(cursor, cueEnd, chunks[i]));
            cursor = cueEnd;
        }

        return cues;
    }

    /// <summary>
    /// Breaks a normalised sentence into cue texts: at most two lines, each no
    /// longer than <see cref="MaxLineChars"/>. Lines are built first and then
    /// paired, which is the only way both limits hold at once - a chunk cut at
    /// <see cref="MaxCueChars"/> can still be one word too long to wrap.
    /// </summary>
    public static IReadOnlyList<string> Chunk(string? text)
    {
        var lines = Lines(text);
        var cues = new List<string>(Math.Max(1, (lines.Count + 1) / 2));
        for (var i = 0; i < lines.Count; i += 2)
            cues.Add(i + 1 < lines.Count ? lines[i] + "\n" + lines[i + 1] : lines[i]);
        return cues;
    }

    /// <summary>The normalised text cut into lines of at most the line limit.</summary>
    public static IReadOnlyList<string> Lines(string? text)
    {
        var clean = Normalize(text);
        if (clean.Length == 0)
            return Array.Empty<string>();

        var lines = new List<string>();
        var current = new StringBuilder();
        foreach (var word in clean.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.Length > 0 && current.Length + 1 + word.Length > MaxLineChars)
            {
                lines.Add(current.ToString());
                current.Clear();
            }

            if (current.Length > 0)
                current.Append(' ');
            current.Append(word);
        }

        if (current.Length > 0)
            lines.Add(current.ToString());

        // A greedy cut can leave the last line as one word - the live pass caught
        // a cue that read only "repairs.". Borrow the word above it while the pair
        // still fits the line limit, so a line carries at least two words whenever
        // the words allow it; a line of one word is never required by the limit.
        for (var i = lines.Count - 1; i > 0; i--)
        {
            var trailing = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (trailing.Length != 1)
                continue;

            var previous = lines[i - 1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Two words would only pass the orphan one line up, so leave a short
            // pair alone rather than churn it.
            if (previous.Length < 3)
                continue;

            var moved = previous[^1] + " " + lines[i];
            if (moved.Length > MaxLineChars)
                continue;

            lines[i - 1] = string.Join(' ', previous[..^1]);
            lines[i] = moved;
        }

        return lines;
    }

    /// <summary>Wraps one cue's words into at most two balanced lines.</summary>
    public static string Wrap(string? text)
    {
        var clean = Normalize(text);
        if (clean.Length <= MaxLineChars)
            return clean;

        var words = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var target = clean.Length / 2;
        var best = -1;
        var bestScore = int.MaxValue;
        var run = 0;
        for (var i = 0; i < words.Length - 1; i++)
        {
            run += words[i].Length + (i == 0 ? 0 : 1);
            // Closest break to the middle that keeps both lines inside the limit.
            var tail = clean.Length - run - 1;
            var score = Math.Abs(run - target);
            if (run <= MaxLineChars && tail <= MaxLineChars && score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }

        // Text that cannot fit two lines at all (a long unbroken token) is left
        // on one line rather than cut mid-word; the player scales it down.
        if (best < 0)
            return clean;

        return string.Join(' ', words.Take(best + 1)) + "\n" +
               string.Join(' ', words.Skip(best + 1));
    }

    /// <summary>
    /// Folds a cue that would flash by into a neighbour, so a cue is never
    /// shorter than <see cref="MinCueSeconds"/> while there is room to absorb it.
    /// </summary>
    private static List<string> MergeFlashes(List<string> chunks, double span)
    {
        if (chunks.Count <= 1)
            return chunks;

        var guard = chunks.Count * 2;
        while (guard-- > 0)
        {
            var total = chunks.Sum(chunk => (double)chunk.Length);
            var index = -1;
            for (var i = 0; i < chunks.Count; i++)
            {
                if (span * chunks[i].Length / total < MinCueSeconds)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
                break;

            var target = index > 0 ? index - 1 : index + 1;
            var merged = index < target
                ? chunks[index] + " " + chunks[target]
                : chunks[target] + " " + chunks[index];
            if (merged.Length > MaxCueChars + 1)
                break;

            chunks[Math.Min(index, target)] = merged;
            chunks.RemoveAt(Math.Max(index, target));
            if (chunks.Count <= 1)
                break;
        }

        return chunks;
    }

    /// <summary>
    /// Splits the segment's time between its cues by length, then lifts any cue
    /// that fell below <see cref="MinCueSeconds"/> by taking the difference from
    /// the cues that have time to spare.
    /// </summary>
    private static double[] Allocate(List<string> chunks, double span)
    {
        var total = chunks.Sum(chunk => (double)chunk.Length);
        var durations = chunks.Select(chunk => span * chunk.Length / total).ToArray();
        var floor = Math.Min(MinCueSeconds, span / chunks.Count);

        for (var pass = 0; pass < 8; pass++)
        {
            var deficit = durations.Where(value => value < floor).Sum(value => floor - value);
            if (deficit <= 1e-6)
                break;

            var spare = durations.Where(value => value > floor).Sum(value => value - floor);
            if (spare <= 1e-6)
                break;

            for (var i = 0; i < durations.Length; i++)
            {
                if (durations[i] > floor)
                    durations[i] -= (durations[i] - floor) * deficit / spare;
                else
                    durations[i] = floor;
            }
        }

        return durations;
    }

    private static bool EndsSentence(string word)
    {
        if (word.Length == 0)
            return false;
        var last = word[^1];
        return last is '.' or '!' or '?' or '…';
    }

    /// <summary>The whole cue list as an SRT file, numbered from one.</summary>
    public static string Srt(IEnumerable<AsrCue> cues)
    {
        var builder = new StringBuilder();
        var index = 1;
        foreach (var cue in cues)
        {
            builder.Append(index++.ToString(CultureInfo.InvariantCulture)).Append('\n');
            builder.Append(Timestamp(cue.Start)).Append(" --> ").Append(Timestamp(cue.End))
                .Append('\n');
            builder.Append(cue.Text).Append('\n');
            builder.Append('\n');
        }

        return builder.ToString();
    }

    /// <summary><c>00:01:02,345</c> - SRT's own comma, not a full stop.</summary>
    public static string Timestamp(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0)
            seconds = 0;

        var span = TimeSpan.FromSeconds(seconds);
        var hours = (int)span.TotalHours;
        return string.Create(CultureInfo.InvariantCulture,
            $"{hours:00}:{span.Minutes:00}:{span.Seconds:00},{span.Milliseconds:000}");
    }
}
