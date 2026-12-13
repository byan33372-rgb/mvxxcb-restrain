using System.Management;
using System.Runtime.InteropServices;

namespace MvxxcbRestrain;

/// <summary>
/// Per-PID sampler: cumulative read bytes (state machine input) AND total
/// CPU seconds (observation, added v0.4.7 so the summary can report how much
/// CPU the scanner consumed inside vs outside throttle windows).
/// Primary path: kernel32 GetProcessIoCounters + GetProcessTimes, both need
/// only PROCESS_QUERY_LIMITED_INFORMATION, sub-millisecond; keeps the 500ms
/// poll honest. Slow fallback: WMI (Win32_Process row), for the rare case the
/// fast handle is denied - the same row carries both counters.
/// All state-machine timing uses wall-clock deltas between samples, never
/// tick counts - see docs/design.md.
/// </summary>
public static class IoSampler
{
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;

    /// <summary>
    /// Sampling verdict for one PID. The fast kernel32 path is ALWAYS probed:
    /// its failure error classifies the target. ERROR_ACCESS_DENIED (5) means
    /// alive but protected (SYSTEM) - the WMI values are authoritative there.
    /// Any other failure (87 = pid gone) returns nulls immediately: WMI keeps
    /// serving STALE rows for killed processes (observed ~2 minutes in field
    /// tests), which made dead targets immortal and starved sampler-based
    /// liveness.
    /// </summary>
    public static (double? ReadBytes, double? CpuSeconds) GetCounters(int processId)
    {
        try
        {
            var fast = Win32Counters(processId, out var fastErr);
            if (fast.ReadBytes.HasValue) return fast; // fast path succeeded (CPU may still be null)
            if (fastErr == ErrorAccessDenied) return WmiCounters(processId); // alive but protected
            return (null, null); // process gone (or sampler broken): never trust stale WMI
        }
        catch
        {
            return (null, null);
        }
    }

    private static (double? ReadBytes, double? CpuSeconds) WmiCounters(int processId)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ReadTransferCount, KernelModeTime, UserModeTime FROM Win32_Process WHERE ProcessId = " + processId);
            // the result collection and its COM-backed objects are IDisposable;
            // leaking them on every tick accumulates native memory
            using var results = searcher.Get();
            foreach (ManagementObject o in results)
            {
                using (o)
                {
                    var bytes = o["ReadTransferCount"] is null ? null : (double?)Convert.ToDouble(o["ReadTransferCount"]);
                    double? cpu = null;
                    if (o["KernelModeTime"] is not null && o["UserModeTime"] is not null)
                    {
                        // 100ns ticks (UInt64) -> seconds
                        cpu = (Convert.ToDouble(o["KernelModeTime"]) + Convert.ToDouble(o["UserModeTime"])) / 10_000_000.0;
                    }
                    return (bytes, cpu);
                }
            }
        }
        catch
        {
            // WMI unavailable or process gone
        }
        return (null, null);
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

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
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr processHandle, out IoCounters ioCounters);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    private static (double? ReadBytes, double? CpuSeconds) Win32Counters(int processId, out int win32Error)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero)
        {
            win32Error = Marshal.GetLastWin32Error();
            return (null, null);
        }
        try
        {
            // A force-killed process whose object is still referenced (e.g. a
            // parent holding a Process object) answers OpenProcess and serves
            // FROZEN IO counters forever - rate alone cannot tell "dead" from
            // "idle". The exit code can: anything but STILL_ACTIVE = zombie.
            if (GetExitCodeProcess(handle, out var exit) && exit != StillActive)
            {
                win32Error = ErrorInvalidParameter;
                return (null, null);
            }
            if (!GetProcessIoCounters(handle, out var counters))
            {
                win32Error = Marshal.GetLastWin32Error();
                return (null, null);
            }
            double? cpu = null;
            if (GetProcessTimes(handle, out _, out _, out var kernel, out var user))
            {
                var k = ((long)kernel.dwHighDateTime << 32) | kernel.dwLowDateTime;
                var u = ((long)user.dwHighDateTime << 32) | user.dwLowDateTime;
                cpu = (k + u) / 10_000_000.0; // 100ns ticks -> seconds
            }
            win32Error = 0;
            return (counters.ReadTransferCount, cpu);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);

    private const uint StillActive = 259;
}
