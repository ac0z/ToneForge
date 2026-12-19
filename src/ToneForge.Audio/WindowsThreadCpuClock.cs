using System.Runtime.InteropServices;

namespace ToneForge.Audio;

/// <summary>Read-only current worker thread CPU clock; values are CPU execution time, not wall time.</summary>
internal static class WindowsThreadCpuClock
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit,
        out long kernel, out long user);

    internal static long? Read100NanosecondUnits()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!GetThreadTimes(GetCurrentThread(), out _, out _, out long kernel, out long user)) return null;
        return kernel >= 0 && user >= 0 && kernel <= long.MaxValue - user ? kernel + user : null;
    }

    internal static double? DeltaMilliseconds(long? before, long? after) =>
        before is long b && after is long a && a >= b ? (a - b) / 10000.0 : null;
}
