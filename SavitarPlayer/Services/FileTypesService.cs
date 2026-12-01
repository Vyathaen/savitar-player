using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SavitarPlayer.Services;

/// <summary>
/// Which of the player's own file types Windows opens with it.
///
/// Windows does not let a program make itself the default handler silently: the
/// per-extension `UserChoice` key is sealed with a hash the shell checks, so a
/// write to it is ignored. What an application may do is declare the types it
/// handles and then ask the shell to show its own list, which the user confirms
/// with one press. That is exactly what happens here - the registration is ours,
/// the consent is Windows' (2026-12-01).
///
/// Two lists, kept apart because they are two different things to the user: a
/// video the player opens in mpv, and a photo it opens in photo mode.
/// </summary>
public static class FileTypesService
{
    public const string AppName = "Savitar Player";

    private const string VideoProgId = "SavitarPlayer.Video";
    private const string PhotoProgId = "SavitarPlayer.Photo";
    private const string CapabilitiesKey = @"Software\SavitarPlayer\Capabilities";

    [ComImport]
    [Guid("1968106d-f3b5-44cf-890e-116fcb9ecef1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationAssociationRegistrationUI
    {
        void LaunchAdvancedAssociationUI([MarshalAs(UnmanagedType.LPWStr)] string pszAppRegName);
    }

    [ComImport]
    [Guid("1f76a169-f994-40ac-8fc8-0959e8874710")]
    private class ApplicationAssociationRegistrationUI
    {
    }

    /// <summary>The extensions the video (or photo) list is measured over.</summary>
    public static IReadOnlyList<string> Extensions(bool photos) =>
        photos ? MediaFormats.ImageExtensions : MediaFormats.VideoExtensions;

    /// <summary>How many of that list Windows currently opens with this player.</summary>
    public static int CountDefault(bool photos)
    {
        var count = 0;
        var ours = photos ? PhotoProgId : VideoProgId;
        foreach (var extension in Extensions(photos))
        {
            if (string.Equals(RegisteredProgId(extension), ours, StringComparison.OrdinalIgnoreCase))
                count++;
        }

        return count;
    }

    /// <summary>
    /// The handler Windows has recorded for one extension: the user's own choice
    /// when there is one, the class default otherwise. Both are read, because a
    /// type nobody picked yet belongs to whichever program claimed the class.
    /// </summary>
    public static string? RegisteredProgId(string extension)
    {
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{extension}\UserChoice");
            if (choice?.GetValue("ProgId") is string chosen && chosen.Length > 0)
                return chosen;

            using var classes = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{extension}");
            return classes?.GetValue(null) as string;
        }
        catch
        {
            // An unreadable key answers "not ours", which is the safe reading.
            return null;
        }
    }

    /// <summary>
    /// Declares the player's own handlers, then opens the shell's list so the user
    /// can tick the types. Returns the count that opens here afterwards, which is
    /// the same number when the dialog was cancelled.
    /// </summary>
    public static int MakeDefault(bool photos)
    {
        Register();
        ShowShellChooser();
        return CountDefault(photos);
    }

    /// <summary>
    /// Writes the ProgIDs and the capability list the shell's dialog reads: without
    /// an entry in RegisteredApplications the dialog has nothing to show for us.
    /// </summary>
    public static void Register()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return;

        try
        {
            using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
            if (classes is null)
                return;

            WriteProgId(classes, VideoProgId, "Video file", exe);
            WriteProgId(classes, PhotoProgId, "Photo", exe);

            using var capabilities = Registry.CurrentUser.CreateSubKey(CapabilitiesKey);
            if (capabilities is null)
                return;

            capabilities.SetValue("ApplicationName", AppName);
            capabilities.SetValue("ApplicationDescription",
                "Plays video and opens photos");

            using var associations = capabilities.CreateSubKey("FileAssociations");
            if (associations is not null)
            {
                foreach (var extension in MediaFormats.VideoExtensions)
                    associations.SetValue(extension, VideoProgId);
                foreach (var extension in MediaFormats.ImageExtensions)
                    associations.SetValue(extension, PhotoProgId);
            }

            using var registered = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications");
            registered?.SetValue(AppName, CapabilitiesKey);

            AppLog.Write("file types: registered video and photo handlers");
        }
        catch (Exception ex)
        {
            AppLog.Write($"file types: registration failed: {ex.Message}");
        }
    }

    private static void WriteProgId(RegistryKey classes, string progId, string label, string exe)
    {
        using var key = classes.CreateSubKey(progId);
        if (key is null)
            return;

        key.SetValue(null, label);

        using (var icon = key.CreateSubKey("DefaultIcon"))
            icon?.SetValue(null, $"\"{exe}\",0");

        using var command = key.CreateSubKey(@"shell\open\command");
        command?.SetValue(null, $"\"{exe}\" \"%1\"");
    }

    /// <summary>
    /// The shell's own "set program associations" list, filtered to this player.
    /// The COM dialog is deprecated but still the only way to ask for a whole set
    /// of types at once; when it is unavailable the Default apps page is opened
    /// instead, which reaches the same decision one type at a time.
    /// </summary>
    private static void ShowShellChooser()
    {
        try
        {
            var ui = (IApplicationAssociationRegistrationUI)new ApplicationAssociationRegistrationUI();
            ui.LaunchAdvancedAssociationUI(AppName);
            return;
        }
        catch (Exception ex)
        {
            AppLog.Write($"file types: the shell list is unavailable ({ex.Message}); opening Default apps");
        }

        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write($"file types: could not open Default apps: {ex.Message}");
        }
    }
}
