using System.IO;

namespace SavitarPlayer.Services;

/// <summary>
/// Where this copy of the player keeps its own files.
///
/// Normally `%LOCALAPPDATA%\SavitarPlayer`. A copy started with
/// `--instance &lt;name&gt;` keeps its log and settings in
/// `%LOCALAPPDATA%\SavitarPlayer\instances\&lt;name&gt;` instead, because two windows
/// beside each other - a share host and a viewer on one PC - would otherwise
/// overwrite each other's preferences and share one log. Shaders, compute packs
/// and caches stay in the shared folder: downloading them twice would be waste.
/// </summary>
public static class AppPaths
{
    private static string? _instance;
    private static string? _folder;

    /// <summary>The root folder every copy shares.</summary>
    public static string SharedFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SavitarPlayer");

    /// <summary>Folder for this copy's log and settings.</summary>
    public static string Folder
    {
        get
        {
            if (_folder is not null)
                return _folder;

            _folder = _instance is null
                ? SharedFolder
                : Path.Combine(SharedFolder, "instances", _instance);
            return _folder;
        }
    }

    /// <summary>Suffix for the single-instance mutex and pipe names; empty for the first copy.</summary>
    public static string Key => _instance is null ? string.Empty : "." + _instance;

    public static void UseInstance(string? instance)
    {
        var clean = Sanitize(instance);
        _instance = clean;
        _folder = null;
    }

    private static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var kept = new string(value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        return kept.Length == 0 ? "instance" : kept;
    }
}
