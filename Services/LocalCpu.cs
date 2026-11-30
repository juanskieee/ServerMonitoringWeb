using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace ServerMonitoringWeb.Services;

// Read-only, whole-machine CPU time on a confirmed local Windows target.
// The one-shot collector already has an external per-address deadline.
internal static class LocalCpu
{
    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FILETIME idle, out FILETIME kernel, out FILETIME user);

    internal static double? ReadPercent()
    {
        // GetSystemTimes is group-scoped on machines with multiple groups.
        // Do not report one group's utilization as the whole machine's CPU.
        if (GetActiveProcessorGroupCount() != 1)
            return null;

        var before = ReadTimes();
        Thread.Sleep(500);
        var after = ReadTimes();

        if (GetActiveProcessorGroupCount() != 1)
            return null;

        return CalculatePercent(before, after);
    }

    private static (ulong Idle, ulong Kernel, ulong User) ReadTimes()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        return (ToTicks(idle), ToTicks(kernel), ToTicks(user));
    }

    private static ulong ToTicks(FILETIME value) =>
        ((ulong)(uint)value.dwHighDateTime << 32) | (uint)value.dwLowDateTime;

    internal static double? CalculatePercent(
        (ulong Idle, ulong Kernel, ulong User) before,
        (ulong Idle, ulong Kernel, ulong User) after)
    {
        if (after.Idle < before.Idle ||
            after.Kernel < before.Kernel ||
            after.User < before.User)
            return null;

        var idle = after.Idle - before.Idle;
        var kernel = after.Kernel - before.Kernel;
        var user = after.User - before.User;

        // Kernel includes idle. Subtract it exactly once.
        if (idle > kernel)
            return null;

        var total = (double)kernel + user;
        if (total <= 0)
            return null;

        return 100.0 * ((double)(kernel - idle) + user) / total;
    }
}
