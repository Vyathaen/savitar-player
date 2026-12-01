using System.IO;

namespace SavitarPlayer.Services;

/// <summary>
/// The videos in one folder, in the order a person names them, and the
/// neighbour a step lands on. The Previous/Next buttons and Autoplay both read
/// this, so they can never disagree about what "next" means.
/// </summary>
public static class FolderVideos
{
    /// <summary>
    /// Video files beside <paramref name="currentFile"/>, natural-ordered by
    /// file name (episode 2 before episode 10). Audio, subtitles, stills and
    /// playlists are not neighbours here: this navigates video containers only,
    /// and a playlist already advances itself inside mpv. A missing or
    /// unreadable folder yields an empty list rather than an error.
    /// </summary>
    public static IReadOnlyList<string> Scan(string? currentFile)
    {
        if (string.IsNullOrWhiteSpace(currentFile) || !File.Exists(currentFile))
            return Array.Empty<string>();
        if (!IsVideo(currentFile) || MediaFormats.IsPlaylist(currentFile))
            return Array.Empty<string>();

        var folder = Path.GetDirectoryName(currentFile);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            return Array.Empty<string>();

        try
        {
            return Directory.EnumerateFiles(folder)
                .Where(IsVideo)
                .OrderBy(Path.GetFileName, NaturalNameComparer.Instance)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (IOException)
        {
            return Array.Empty<string>();
        }
        catch (UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    public static bool IsVideo(string path)
        => MediaFormats.VideoExtensions.Any(extension =>
            string.Equals(extension, Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The file <paramref name="delta"/> places away from the current one, or
    /// null at either end: the ends do not wrap, so a first or last file offers
    /// no button rather than jumping across the folder.
    /// </summary>
    public static string? Sibling(IReadOnlyList<string> files, string? currentFile, int delta)
    {
        if (files.Count == 0 || string.IsNullOrWhiteSpace(currentFile) || delta == 0)
            return null;

        var current = Path.GetFullPath(currentFile);
        var index = -1;
        for (var i = 0; i < files.Count; i++)
        {
            if (string.Equals(Path.GetFullPath(files[i]), current, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
            return null;

        var target = index + delta;
        return target >= 0 && target < files.Count ? files[target] : null;
    }
}

/// <summary>
/// Case-insensitive file-name order with digit runs compared as numbers, so
/// "Episode 2" sorts before "Episode 10" instead of after it. Used only for the
/// folder's video list.
/// </summary>
public sealed class NaturalNameComparer : IComparer<string?>
{
    public static NaturalNameComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
            return 0;
        if (x is null)
            return -1;
        if (y is null)
            return 1;

        var i = 0;
        var j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                var startX = i;
                var startY = j;
                while (i < x.Length && char.IsAsciiDigit(x[i]))
                    i++;
                while (j < y.Length && char.IsAsciiDigit(y[j]))
                    j++;

                var numberX = x.AsSpan(startX, i - startX).TrimStart('0');
                var numberY = y.AsSpan(startY, j - startY).TrimStart('0');
                if (numberX.Length != numberY.Length)
                    return numberX.Length - numberY.Length;

                var digits = numberX.CompareTo(numberY, StringComparison.Ordinal);
                if (digits != 0)
                    return digits;

                continue;
            }

            var letters = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
            if (letters != 0)
                return letters;
            i++;
            j++;
        }

        return (x.Length - i) - (y.Length - j);
    }
}
