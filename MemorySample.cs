using System;
using System.Runtime.InteropServices;

namespace Liquidwarp.HitchScope;

// Read on the CSV worker. No Unity APIs or thread-specific counters here.
internal readonly record struct MemorySample(long WorkingSet, long PrivateBytes, long AvailablePhysical,
    long ClrTotalAllocated, long ClrCommitted, long ClrGcIndex)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage;
        public nuint PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern int K32GetProcessMemoryInfo(nint process, out ProcessMemoryCountersEx counters, uint size);

    [DllImport("kernel32.dll")]
    private static extern int GlobalMemoryStatusEx(ref MemoryStatusEx status);

    internal static MemorySample Read()
    {
        long workingSet = -1, privateBytes = -1, available = -1;
        if (OperatingSystem.IsWindows())
        {
            if (K32GetProcessMemoryInfo(GetCurrentProcess(), out var process,
                (uint)Marshal.SizeOf<ProcessMemoryCountersEx>()) != 0)
            {
                workingSet = (long)process.WorkingSetSize;
                privateBytes = (long)process.PrivateUsage;
            }

            var system = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref system) != 0)
                available = (long)system.AvailPhys;
        }

        // The precise allocation count can suspend the runtime. The commit figure belongs
        // to the last GC, which may predate the entire raid during a no-GC region.
        long allocated = GC.GetTotalAllocatedBytes(precise: false);
        var gc = GC.GetGCMemoryInfo();
        return new(workingSet, privateBytes, available, allocated,
            gc.Index == 0 ? -1 : gc.TotalCommittedBytes, gc.Index);
    }
}
