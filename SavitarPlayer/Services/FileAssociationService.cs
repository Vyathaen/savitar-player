using System.IO;
using Microsoft.Win32;
using SavitarPlayer.Interop;

namespace SavitarPlayer.Services;

/// <summary>
/// Keeps the per-user "Open with" registration pointing at the running
/// executable. The keys are only rewritten when a value actually differs: every
/// write was followed by <c>SHCNE_ASSOCCHANGED</c>, and that notification makes
/// Explorer re-extract every icon on the desktop, so a launch with nothing to
/// update flashed the whole desktop's shortcuts white (0.60.75).
/// </summary>
public static class FileAssociationService
{
    public static void Refresh()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) ||
            !File.Exists(exe) ||
            !string.Equals(Path.GetFileName(exe), "SavitarPlayer.exe", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            using var app = Registry.CurrentUser.CreateSubKey(
                @"Software\Classes\Applications\SavitarPlayer.exe");
            if (app is null)
                return;

            var changed = false;

            changed |= SetIfDifferent(app, null, "Savitar Player");
            changed |= SetIfDifferent(app, "FriendlyAppName", "Savitar Player");
            changed |= SetIfDifferent(app, "ApplicationName", "Savitar Player");
            changed |= SetIfDifferent(app, "ApplicationCompany", "Savitar Player");
            if (app.GetValue("NoOpenWith") is not null)
            {
                app.DeleteValue("NoOpenWith", throwOnMissingValue: false);
                changed = true;
            }

            using (var icon = app.CreateSubKey("DefaultIcon"))
                changed |= icon is not null && SetIfDifferent(icon, null, $"\"{exe}\",0");

            using (var command = app.CreateSubKey(@"shell\open\command"))
                changed |= command is not null && SetIfDifferent(command, null, $"\"{exe}\" \"%1\"");

            using (var types = app.CreateSubKey("SupportedTypes"))
            {
                foreach (var extension in MediaFormats.AssociationExtensions)
                    changed |= types is not null && SetIfDifferent(types, extension, string.Empty);
            }

            // Only a real change is worth telling the shell about. Unconditional
            // notifications are what made every launch repaint the desktop.
            if (changed)
            {
                NativeMethods.SHChangeNotify(
                    NativeMethods.SHCNE_ASSOCCHANGED,
                    NativeMethods.SHCNF_IDLIST,
                    IntPtr.Zero,
                    IntPtr.Zero);
                AppLog.Write("file association: registration updated");
            }

            // Drop the stale pre-rename entry so Explorer's "Open with" list
            // does not show two copies of the player.
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(
                    @"Software\Classes\Applications\VividPlayer.exe",
                    throwOnMissingSubKey: false);
            }
            catch
            {
                // Removing an old registration is best-effort.
            }
        }
        catch
        {
            // Association registration is best-effort and must never block startup.
        }
    }

    /// <summary>Writes a value only when it differs, and reports whether it did.</summary>
    private static bool SetIfDifferent(RegistryKey key, string? name, object value)
    {
        var current = key.GetValue(name);
        if (current is not null && Equals(current.ToString(), value.ToString()))
            return false;

        key.SetValue(name, value);
        return true;
    }
}
