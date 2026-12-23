using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Liquidwarp.HitchScope;

internal enum CallKind { Patch, Managed, Eft }

internal readonly record struct ModLeader(string? Mod, long ModTotal, string? Callback, int Calls, long CallbackTotal);
internal readonly record struct CallbackPeak(string? Mod, string? Callback, long Value);
internal readonly record struct PatchSummary(int Calls, long Ticks, long Bytes, ModLeader Time, ModLeader Allocation,
    CallbackPeak Longest = default, CallbackPeak Largest = default, long ProbeTicks = 0);

internal sealed class PatchMeter(CsvWriter writer)
{
    internal sealed class Mod(string name, CallKind kind = CallKind.Patch)
    {
        internal readonly string Name = name;
        internal readonly CallKind Kind = kind;
        internal long Ticks, Bytes;
        internal Callback? Slowest, Largest;

        internal ModLeader TimeLeader => new(Name, Ticks, Slowest?.Name, Slowest?.Calls ?? 0, Slowest?.Ticks ?? 0);
        internal ModLeader AllocationLeader => new(Name, Bytes, Largest?.Name, Largest?.Calls ?? 0, Largest?.Bytes ?? 0);
    }

    internal sealed class Callback(Mod mod, string name, bool track = false)
    {
        internal readonly Mod Mod = mod;
        internal readonly string Name = name;
        internal readonly MethodTotals? Totals = track ? new MethodTotals() : null;
        internal long Ticks, Bytes;
        internal int Calls;
    }

    internal sealed class MethodTotals
    {
        internal int OuterCalls;
        internal long InclusiveTicks, InclusiveBytes;
    }

    // Keep one nesting clock across all categories. A bot tick can call a mod
    // patch which can itself call another EFT target.
    private readonly Bucket[] _buckets = [new(), new(), new()];
    private long _totalTicks, _totalAllocatedBytes, _probeTicks;
    private int _targetDepth;

    internal void Reserve(CallKind kind, int count) => _buckets[(int)kind].Active.EnsureCapacity(count);

    // A call can contain other measured calls. Capture cumulative totals on entry so
    // the finalizer can isolate child costs without allocating a stack or a timer.
    internal struct Sample
    {
        internal long Start, Allocated, PriorTicks, PriorBytes, PriorProbeTicks;
    }

    internal void Begin(Callback callback, long entry, out Sample sample)
    {
        // A GUI window delegate can run independently of its host's OnGUI.
        // Count enclosing selected methods only, ignoring unrelated probes.
        if (callback.Totals is { } totals)
        {
            if (_targetDepth == 0) totals.OuterCalls++;
            _targetDepth++;
        }
        sample.PriorTicks = _totalTicks;
        sample.PriorBytes = _totalAllocatedBytes;
        sample.Allocated = GC.GetAllocatedBytesForCurrentThread();
        sample.Start = Stopwatch.GetTimestamp();
        _probeTicks += sample.Start - entry;
        _buckets[(int)callback.Mod.Kind].ProbeTicks += sample.Start - entry;
        sample.PriorProbeTicks = _probeTicks;
    }

    internal void End(Callback callback, in Sample sample, long end)
    {
        long allocated = GC.GetAllocatedBytesForCurrentThread() - sample.Allocated;
        long duration = end - sample.Start - (_probeTicks - sample.PriorProbeTicks);
        long selfTicks = duration - (_totalTicks - sample.PriorTicks);
        long selfBytes = allocated - (_totalAllocatedBytes - sample.PriorBytes);

        _totalTicks += selfTicks;
        _totalAllocatedBytes += selfBytes;
        var bucket = _buckets[(int)callback.Mod.Kind];
        bucket.Accumulate(callback, selfTicks, selfBytes);
        if (callback.Totals is { } totals)
        {
            _targetDepth--;
            totals.InclusiveTicks += duration;
            totals.InclusiveBytes += allocated;
        }
        writer.RecordCall(sample.Start, duration, allocated, selfTicks, selfBytes, callback.Mod.Name, callback.Name,
            callback.Mod.Kind);

        // Charge the measured entry and finalizer work to the recorder. An enclosing
        // callback will exclude it from both its inclusive time and its self time.
        long overhead = Stopwatch.GetTimestamp() - end;
        _probeTicks += overhead;
        bucket.ProbeTicks += overhead;
    }

    internal PatchSummary FinishFrame() => FinishFrame(out _, out _);

    internal PatchSummary FinishFrame(out PatchSummary managed, out PatchSummary eft)
    {
        _totalTicks = _totalAllocatedBytes = _probeTicks = 0;
        managed = _buckets[(int)CallKind.Managed].FinishFrame(writer);
        eft = _buckets[(int)CallKind.Eft].FinishFrame(writer);
        return _buckets[(int)CallKind.Patch].FinishFrame(writer);
    }

    private sealed class Bucket
    {
        internal readonly List<Callback> Active = new();
        internal long ProbeTicks;
        private CallbackPeak _longest, _largest;

        internal void Accumulate(Callback callback, long ticks, long bytes)
        {
            if (callback.Calls++ == 0) Active.Add(callback);
            callback.Ticks += ticks;
            callback.Bytes += bytes;
            if (ticks > _longest.Value) _longest = new CallbackPeak(callback.Mod.Name, callback.Name, ticks);
            if (bytes > _largest.Value) _largest = new CallbackPeak(callback.Mod.Name, callback.Name, bytes);
        }

        internal PatchSummary FinishFrame(CsvWriter writer)
        {
            if (Active.Count == 0) return default;
            int calls = 0;
            long ticks = 0, bytes = 0;
            Mod? slowest = null, largest = null;
            foreach (var callback in Active)
            {
                if (callback.Totals is { } totals)
                {
                    writer.RecordMethod(callback, totals);
                    totals.OuterCalls = 0;
                    totals.InclusiveTicks = totals.InclusiveBytes = 0;
                }
                calls += callback.Calls;
                ticks += callback.Ticks;
                bytes += callback.Bytes;
                var mod = callback.Mod;
                mod.Ticks += callback.Ticks;
                mod.Bytes += callback.Bytes;
                if (mod.Ticks > (slowest?.Ticks ?? 0)) slowest = mod;
                if (mod.Bytes > (largest?.Bytes ?? 0)) largest = mod;
                if (callback.Ticks > (mod.Slowest?.Ticks ?? 0)) mod.Slowest = callback;
                if (callback.Bytes > (mod.Largest?.Bytes ?? 0)) mod.Largest = callback;
            }

            var result = new PatchSummary(calls, ticks, bytes,
                slowest?.TimeLeader ?? default, largest?.AllocationLeader ?? default, _longest, _largest, ProbeTicks);
            ResetFrame();
            return result;
        }

        private void ResetFrame()
        {
            foreach (var callback in Active)
            {
                callback.Calls = 0;
                callback.Ticks = callback.Bytes = 0;
                callback.Mod.Ticks = callback.Mod.Bytes = 0;
                callback.Mod.Slowest = callback.Mod.Largest = null;
            }
            Active.Clear();
            ProbeTicks = 0;
            _longest = _largest = default;
        }
    }
}
