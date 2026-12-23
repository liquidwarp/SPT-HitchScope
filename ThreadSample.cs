using System;
using System.Runtime.InteropServices;

namespace Liquidwarp.HitchScope;

// The Windows pseudo-handle always refers to the calling thread. Sample it on
// Unity's thread, never on the CSV worker. CPU time uses 100 ns units, not QPC.
internal readonly record struct ThreadSample(long CpuTicks, long Cycles)
{
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern int GetThreadTimes(nint thread, out long created, out long exited,
        out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern int QueryThreadCycleTime(nint thread, out long cycles);

    internal static ThreadSample Read()
    {
        if (!OperatingSystem.IsWindows()) return default;
        nint currentThread = GetCurrentThread();
        long ticks = GetThreadTimes(currentThread, out _, out _, out long kernel, out long user) != 0
            ? kernel + user : -1;
        return new(ticks, QueryThreadCycleTime(currentThread, out long cycles) != 0 ? cycles : -1);
    }

    internal double CpuMsSince(ThreadSample start) =>
        start == default || start.CpuTicks < 0 || CpuTicks < start.CpuTicks || this == default
            ? -1 : (CpuTicks - start.CpuTicks) / (double)TimeSpan.TicksPerMillisecond;

    internal long CyclesSince(ThreadSample start) =>
        start == default || start.Cycles < 0 || Cycles < start.Cycles || this == default ? -1 : Cycles - start.Cycles;
}
