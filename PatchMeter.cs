using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Liquidwarp.HitchScope;

internal readonly record struct ModLeader(string? Mod, long ModTotal, string? Callback, int Calls, long CallbackTotal);
internal readonly record struct CallbackPeak(string? Mod, string? Callback, long Value);
internal readonly record struct PatchSummary(int Calls, long Ticks, long Bytes, ModLeader Time, ModLeader Allocation,
    CallbackPeak Longest = default, CallbackPeak Largest = default, long ProbeTicks = 0);

internal sealed class PatchMeter(CsvWriter writer)
{
    internal sealed class Mod(string name)
    {
        internal readonly string Name = name;
        internal long Ticks, Bytes;
        internal Callback? Slowest, Largest;

        internal ModLeader TimeLeader => new(Name, Ticks, Slowest?.Name, Slowest?.Calls ?? 0, Slowest?.Ticks ?? 0);
        internal ModLeader AllocationLeader => new(Name, Bytes, Largest?.Name, Largest?.Calls ?? 0, Largest?.Bytes ?? 0);
    }

    internal sealed class Callback(Mod mod, string name)
    {
        internal readonly Mod Mod = mod;
        internal readonly string Name = name;
        internal long Ticks, Bytes;
        internal int Calls;
    }

    private readonly List<Callback> _activeCallbacks = new();
    private long _totalTicks, _totalAllocatedBytes, _probeTicks;
    private CallbackPeak _longest, _largest;

    internal void Reserve(int count) => _activeCallbacks.EnsureCapacity(count);

    // A call can contain other measured calls. Capture cumulative totals on entry so
    // the finalizer can isolate child costs without allocating a stack or a timer.
    internal struct Sample
    {
        internal long Start, Allocated, PriorTicks, PriorBytes, PriorProbeTicks;
    }

    internal void Begin(long entry, out Sample sample)
    {
        sample.PriorTicks = _totalTicks;
        sample.PriorBytes = _totalAllocatedBytes;
        sample.Allocated = GC.GetAllocatedBytesForCurrentThread();
        sample.Start = Stopwatch.GetTimestamp();
        _probeTicks += sample.Start - entry;
        sample.PriorProbeTicks = _probeTicks;
    }

    internal void End(Callback callback, in Sample sample, long end)
    {
        long allocated = GC.GetAllocatedBytesForCurrentThread() - sample.Allocated;
        long duration = end - sample.Start - (_probeTicks - sample.PriorProbeTicks);
        long selfTicks = duration - (_totalTicks - sample.PriorTicks);
        long selfBytes = allocated - (_totalAllocatedBytes - sample.PriorBytes);

        Accumulate(callback, selfTicks, selfBytes);
        writer.RecordCall(sample.Start, duration, allocated, selfTicks, selfBytes, callback.Mod.Name, callback.Name);

        // Charge the measured entry and finalizer work to the recorder. An enclosing
        // callback will exclude it from both its inclusive time and its self time.
        _probeTicks += Stopwatch.GetTimestamp() - end;
    }

    private void Accumulate(Callback callback, long ticks, long bytes)
    {
        _totalTicks += ticks;
        _totalAllocatedBytes += bytes;
        if (callback.Calls++ == 0) _activeCallbacks.Add(callback);
        callback.Ticks += ticks;
        callback.Bytes += bytes;
        if (ticks > _longest.Value) _longest = new CallbackPeak(callback.Mod.Name, callback.Name, ticks);
        if (bytes > _largest.Value) _largest = new CallbackPeak(callback.Mod.Name, callback.Name, bytes);
    }

    internal PatchSummary FinishFrame()
    {
        int calls = 0;
        Mod? slowest = null, largest = null;
        foreach (var callback in _activeCallbacks)
        {
            calls += callback.Calls;
            var mod = callback.Mod;
            mod.Ticks += callback.Ticks;
            mod.Bytes += callback.Bytes;
            if (mod.Ticks > (slowest?.Ticks ?? 0)) slowest = mod;
            if (mod.Bytes > (largest?.Bytes ?? 0)) largest = mod;
            if (callback.Ticks > (mod.Slowest?.Ticks ?? 0)) mod.Slowest = callback;
            if (callback.Bytes > (mod.Largest?.Bytes ?? 0)) mod.Largest = callback;
        }

        var result = new PatchSummary(calls, _totalTicks, _totalAllocatedBytes,
            slowest?.TimeLeader ?? default, largest?.AllocationLeader ?? default, _longest, _largest, _probeTicks);
        ResetFrame();
        return result;
    }

    private void ResetFrame()
    {
        foreach (var callback in _activeCallbacks)
        {
            callback.Calls = 0;
            callback.Ticks = callback.Bytes = 0;
            callback.Mod.Ticks = callback.Mod.Bytes = 0;
            callback.Mod.Slowest = callback.Mod.Largest = null;
        }
        _activeCallbacks.Clear();
        _totalTicks = _totalAllocatedBytes = _probeTicks = 0;
        _longest = _largest = default;
    }
}
