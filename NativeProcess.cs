using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;

/// <summary>Puts this process in a Windows job that kills every member when its last handle closes. The
/// handle is this process's alone and is never closed by hand, so when the process ends, however it
/// ends (exit, crash, killed), Windows closes it and the children it started (gh) go with it. A child
/// joins the job by being started from a member, so call <see cref="Join"/> before starting any.
/// Best effort: off Windows, or where the job cannot be made, it does nothing.</summary>
internal static class KillOnExitJob
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION: the basic limits, the I/O counters, then four sizes.
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    public static void Join()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        try
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) { return; }
            var limits = new ExtendedLimits { LimitFlags = KillOnJobClose };
            if (SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
            {
                AssignProcessToJobObject(job, GetCurrentProcess());
            }
            // The handle is deliberately left open: closing it is what kills the job.
        }
        catch { }
    }
}

/// <summary>Keeps this process's stdout and stderr out of the processes it starts. A start from .NET passes on every handle
/// marked inheritable, and the pipes Claude Code reads a status line through are: a background process started from a render
/// held Claude Code's end open until it exited, though the render had long finished (2026-12-13: a render that started a
/// self-update check exited at 52 ms and its stdout closed at 1677 ms; one that spawned a PR refresh, 142 and 840 ms, and a
/// refresh may wait 30 s on gh). Call before starting one. Stdin stays as it is: the read end of a pipe holds nothing open on
/// the writer's side. Best effort: off Windows, or for a handle that is not there, it does nothing.</summary>
internal static class StdHandles
{
    private const int StdOutput = -11, StdError = -12;
    private const uint HandleFlagInherit = 1;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    public static void KeepFromChildren()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        foreach (int which in new[] { StdOutput, StdError })
        {
            IntPtr handle = GetStdHandle(which);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1)) { SetHandleInformation(handle, HandleFlagInherit, 0); }
        }
    }
}
