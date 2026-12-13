using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;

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
