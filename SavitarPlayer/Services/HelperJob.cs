using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SavitarPlayer.Services;

/// <summary>
/// One Windows job object for every program the player starts - ffmpeg for
/// thumbnails, cropdetect, waveform and export, the speech engine, the
/// translator, the throwaway mpv that lists audio devices, and mpv itself - with
/// <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> set.
///
/// The kernel ends the job's processes when the last handle to the job closes, and
/// the only handle is this process's own. So a crash, or a TerminateProcess from
/// Task Manager, takes the children with it even though no managed code runs and
/// <see cref="HelperProcess.Terminate"/> is never called. Per-path kills stay as
/// the tidy path; this is the one that covers the untidy ones (0.60.6).
///
/// The handle is never closed on purpose: closing it is what kills the children,
/// so the only moment it may happen is process exit. A job that cannot be created,
/// or a child that cannot be assigned (an outer job that refuses nesting, which is
/// pre-Windows-8 behaviour), leaves the player on per-path kills exactly as it was,
/// and says so once in the log.
/// </summary>
public static class HelperJob
{
    private const int ExtendedLimitInformationClass = 9;
    private const uint LimitKillOnJobClose = 0x2000;

    private static readonly object Sync = new();
    private static IntPtr _job;
    private static bool _refused;

    /// <summary>
    /// Puts a started child in the job, so it dies with the player. True when the
    /// process is in the job now. False is not an error - the caller's own path
    /// still stops it - so nothing here throws.
    /// </summary>
    public static bool Attach(Process? process)
    {
        if (process is null)
            return false;

        lock (Sync)
        {
            var job = Job();
            if (job == IntPtr.Zero)
                return false;

            IntPtr handle;
            try
            {
                handle = process.Handle;
            }
            catch (Exception)
            {
                // No handle: the child has already gone.
                return false;
            }

            if (AssignProcessToJobObject(job, handle))
                return true;

            Refuse("the system would not put a child in the job (" +
                   Marshal.GetLastWin32Error() + ")");
            return false;
        }
    }

    /// <summary>Whether the child is in this player's job - the testable half of the contract.</summary>
    public static bool IsInJob(Process? process)
    {
        if (process is null)
            return false;

        lock (Sync)
        {
            if (_job == IntPtr.Zero)
                return false;

            try
            {
                return IsProcessInJob(process.Handle, _job, out var inside) && inside;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>The job, created on first use; zero once the platform has refused one.</summary>
    private static IntPtr Job()
    {
        if (_job != IntPtr.Zero || _refused)
            return _job;

        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            Refuse("CreateJobObject failed with " + Marshal.GetLastWin32Error());
            return IntPtr.Zero;
        }

        var information = new ExtendedLimitInformation
        {
            BasicLimitInformation = new BasicLimitInformation
            {
                LimitFlags = LimitKillOnJobClose
            }
        };
        if (!SetInformationJobObject(
                job, ExtendedLimitInformationClass, ref information,
                Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            Refuse("SetInformationJobObject failed with " + Marshal.GetLastWin32Error());
            CloseHandle(job);
            return IntPtr.Zero;
        }

        _job = job;
        return _job;
    }

    /// <summary>
    /// Gives up on the job once, and says why. Every later start skips the
    /// attempt rather than retrying a call that the platform has already refused.
    /// </summary>
    private static void Refuse(string why)
    {
        _refused = true;
        AppLog.Write("helper job: " + why + " - helpers stay on per-path kills only");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr job, int informationClass, ref ExtendedLimitInformation information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool inside);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
