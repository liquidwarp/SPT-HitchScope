using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Text;
using System.Threading;

namespace Liquidwarp.HitchScope;

internal readonly record struct Counters(long Allocated, long PauseTicks, int Gen0, int Gen1,
    int Gen2, int UnityCollections, long UnityUsed, int UnityMode, bool InRaid = false, ThreadSample Thread = default,
    bool ClrNoGc = false)
{
    internal static Counters Read(int collections, long used, int mode, bool inRaid = false) => new(
        GC.GetAllocatedBytesForCurrentThread(), GC.GetTotalPauseDuration().Ticks,
        GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
        collections, used, mode, inRaid, ThreadSample.Read(), GCSettings.LatencyMode == GCLatencyMode.NoGCRegion);
}

internal readonly record struct Frame(int Number, long End, long Gap, long Late, int FixedTicks,
    bool Focused, Counters Current, Counters Previous, PatchSummary Patches, int DroppedCalls,
    ThreadSample LateThread, PatchSummary Managed, PatchSummary Eft, int DroppedMethods);

internal readonly record struct Call(int Frame, long Start, long Duration, long Allocated,
    long SelfTicks, long SelfBytes, string Mod, string Callback, CallKind Kind);

internal readonly record struct MethodRow(int Frame, string Mod, string Callback, int Calls, int OuterCalls,
    long InclusiveTicks, long InclusiveBytes, long SelfTicks, long SelfBytes);

// One producer (Unity) and one consumer (the writer). The volatile indices publish
// completed slots. Leave one slot empty to distinguish full from empty.
internal sealed class RingBuffer<T>(int capacity) where T : struct
{
    private readonly T[] _items = new T[capacity];
    private volatile int _head, _tail;
    internal int Dropped { get; private set; }

    internal bool TryWrite(in T item)
    {
        int next = (_head + 1) % _items.Length;
        if (next == _tail)
        {
            Dropped++;
            return false;
        }
        _items[_head] = item;
        _head = next;
        return true;
    }

    internal void Drain(Action<T> consume)
    {
        int end = _head;
        while (_tail != end)
        {
            consume(_items[_tail]);
            _tail = (_tail + 1) % _items.Length;
        }
    }
}

internal sealed class CsvWriter : IDisposable
{
    private readonly RingBuffer<Frame> _frames = new(4096);
    private readonly RingBuffer<Call>? _calls;
    private readonly RingBuffer<MethodRow>? _methods;
    private readonly long _minTicks;
    private readonly int _minBytes;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new(false);
    private bool _stopped;
    internal volatile Exception? Error;
    internal int Dropped => _frames.Dropped;
    internal int DroppedCalls => _calls?.Dropped ?? 0;
    internal int DroppedMethods => _methods?.Dropped ?? 0;
    private int _droppedThisFrame;
    private int _droppedMethodsThisFrame;
    private long _start, _previous;
    private int _frame;
    private Counters _last;

    internal CsvWriter(string path, string? callPath = null, int minUs = 500, int minBytes = 4096,
        string? methodPath = null, string? memoryPath = null)
    {
        if (callPath != null) _calls = new RingBuffer<Call>(32768);
        if (methodPath != null) _methods = new RingBuffer<MethodRow>(16384);
        _minTicks = (long)Math.Ceiling(minUs * (double)Stopwatch.Frequency / 1_000_000);
        _minBytes = minBytes;
        _thread = new Thread(() => WriteFiles(path, callPath, methodPath, memoryPath)) { Name = "HitchScope CSV", IsBackground = true };
        _thread.Start();
    }

    // Snapshot before FinishFrame resets the live callback and Record advances the frame.
    internal void RecordMethod(PatchMeter.Callback callback, PatchMeter.MethodTotals totals)
    {
        if (_methods == null || _previous == 0) return;
        var row = new MethodRow(_frame, callback.Mod.Name, callback.Name, callback.Calls, totals.OuterCalls,
            totals.InclusiveTicks, totals.InclusiveBytes, callback.Ticks, callback.Bytes);
        if (!_methods.TryWrite(row)) _droppedMethodsThisFrame++;
    }

    internal void RecordCall(long start, long duration, long allocated, long selfTicks, long selfBytes,
        string mod, string callback, CallKind kind = CallKind.Patch)
    {
        if ((duration < _minTicks && allocated < _minBytes) || _calls == null || _previous == 0) return;
        // The current Update opened this interval. Record() closes it at the next Update.
        var call = new Call(_frame, start - _start, duration, allocated, selfTicks, selfBytes, mod, callback, kind);
        if (!_calls.TryWrite(call)) _droppedThisFrame++;
    }

    internal void Record(int number, long now, long late, int fixedTicks, bool focused, in Counters current,
        in PatchSummary patches = default, ThreadSample lateThread = default,
        in PatchSummary managed = default, in PatchSummary eft = default)
    {
        if (_previous == 0)
        {
            Volatile.Write(ref _start, now);
        }
        else
        {
            _frames.TryWrite(new Frame(_frame, now - _start, now - _previous,
                late >= _previous ? late - _previous : -1, fixedTicks, focused, current, _last, patches, _droppedThisFrame,
                lateThread, managed, eft, _droppedMethodsThisFrame));
        }
        // Advance even on overflow so the next gap never includes discarded frames.
        _previous = now;
        _frame = number;
        _last = current;
        _droppedThisFrame = 0;
        _droppedMethodsThisFrame = 0;
    }

    internal bool Stop()
    {
        if (_stopped) return true;
        _stop.Set();
        if (!_thread.Join(1500)) return false;
        _stop.Dispose();
        _stopped = true;
        return true;
    }

    public void Dispose() => Stop();

    private static StreamWriter Open(string path) =>
        new(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));

    private void WriteFiles(string path, string? callPath, string? methodPath, string? memoryPath)
    {
        try
        {
            using var file = Open(path);
            using var details = callPath == null ? null : Open(callPath);
            using var memory = memoryPath == null ? null : Open(memoryPath);
            var line = new StringBuilder(512);
            file.WriteLine("frame,end_ms,gap_ms,update_to_late_ms,fixed_ticks,focused," +
                "clr_main_alloc_bytes,clr_pause_ms,clr_gen0,clr_gen1,clr_gen2," +
                "unity_collections,unity_used_bytes,unity_gc_mode," +
                "patch_calls,patch_ms,patch_alloc_bytes,top_time_mod,top_mod_ms,top_time_callback," +
                "top_alloc_mod,top_mod_alloc_bytes,top_alloc_callback," +
                "top_time_callback_calls,top_time_callback_ms,top_alloc_callback_calls,top_alloc_callback_bytes," +
                "longest_call_mod,longest_call_callback,longest_call_ms," +
                "largest_call_mod,largest_call_callback,largest_call_bytes,dropped_calls,patch_probe_ms,in_raid," +
                "main_cpu_ms,update_to_late_cpu_ms,main_cycles,update_to_late_cycles" +
                GroupHeader("managed") + GroupHeader("eft") + ",dropped_methods,clr_no_gc");
            file.Flush();
            details?.WriteLine("frame,start_ms,duration_ms,alloc_bytes,self_ms,self_alloc_bytes,mod,callback,kind");
            details?.Flush();
            memory?.WriteLine("elapsed_ms,process_working_set_bytes,process_private_bytes,system_available_physical_bytes," +
                "clr_total_alloc_bytes,clr_committed_bytes,clr_gc_index");
            memory?.Flush();
            Action<Frame> writeFrame = frame => WriteFrame(file, line, frame);
            Action<Call> writeCall = call => WriteCall(details!, line, call);
            StreamWriter? methods = null;
            Action<MethodRow> writeMethod = row =>
            {
                if (methods == null)
                {
                    methods = Open(methodPath!);
                    methods.WriteLine("frame,mod,callback,calls,outer_calls,duration_ms,alloc_bytes,self_ms,self_alloc_bytes");
                }
                line.Clear();
                line.Append(CultureInfo.InvariantCulture, $"{row.Frame},");
                AppendName(line, row.Mod);
                AppendName(line.Append(','), row.Callback);
                line.Append(CultureInfo.InvariantCulture,
                    $",{row.Calls},{row.OuterCalls},{Ms(row.InclusiveTicks):F4},{row.InclusiveBytes},{Ms(row.SelfTicks):F4},{row.SelfBytes}");
                methods.WriteLine(line);
            };
            try
            {
                long now = Stopwatch.GetTimestamp();
                long nextFlush = now + 5 * Stopwatch.Frequency;
                long nextSample = memory == null ? long.MaxValue : now + Stopwatch.Frequency;
                while (true)
                {
                    long wait = Math.Min(nextSample, nextFlush) - Stopwatch.GetTimestamp();
                    bool last = _stop.Wait((int)Math.Ceiling(Ms(Math.Max(0, wait))));
                    now = Stopwatch.GetTimestamp();
                    if (memory != null && (last || now >= nextSample))
                    {
                        long start = Volatile.Read(ref _start);
                        if (start != 0 && now >= start)
                            WriteMemory(memory, line, now - start, MemorySample.Read());
                        // After a stall, record only the actual observation, never catch-up rows.
                        nextSample = now + Stopwatch.Frequency;
                    }
                    if (!last && now < nextFlush) continue;
                    nextFlush = now + 5 * Stopwatch.Frequency;
                    memory?.Flush();
                    _frames.Drain(writeFrame);
                    file.Flush();
                    _calls?.Drain(writeCall);
                    details?.Flush();
                    _methods?.Drain(writeMethod);
                    methods?.Flush();
                    if (last) break;
                }
            }
            finally { methods?.Dispose(); }
        }
        catch (Exception error) { Error = error; }
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static void WriteMemory(StreamWriter file, StringBuilder line, long elapsed, in MemorySample sample)
    {
        line.Clear();
        line.Append(CultureInfo.InvariantCulture,
            $"{Ms(elapsed):F3},{sample.WorkingSet},{sample.PrivateBytes},{sample.AvailablePhysical}," +
            $"{sample.ClrTotalAllocated},{sample.ClrCommitted},{sample.ClrGcIndex}");
        file.WriteLine(line);
    }

    private static void AppendName(StringBuilder line, string? name)
    {
        if (name == null) return;
        line.Append('"');
        int start = line.Length;
        line.Append(name);
        if (name.Contains('"')) line.Replace("\"", "\"\"", start, name.Length);
        line.Append('"');
    }

    private static void WriteCall(StreamWriter details, StringBuilder line, in Call call)
    {
        line.Clear();
        line.Append(CultureInfo.InvariantCulture,
            $"{call.Frame},{Ms(call.Start):F4},{Ms(call.Duration):F4},{call.Allocated}," +
            $"{Ms(call.SelfTicks):F4},{call.SelfBytes},");
        AppendName(line, call.Mod);
        AppendName(line.Append(','), call.Callback);
        line.Append(call.Kind switch { CallKind.Managed => ",managed", CallKind.Eft => ",eft", _ => ",patch" });
        details.WriteLine(line);
    }

    private static string GroupHeader(string k) =>
        $",{k}_calls,{k}_ms,{k}_alloc_bytes,{k}_probe_ms,{k}_top_mod,{k}_top_mod_ms," +
        $"{k}_top_callback,{k}_top_callback_calls,{k}_top_callback_ms,{k}_top_alloc_mod,{k}_top_mod_alloc_bytes," +
        $"{k}_top_alloc_callback,{k}_top_callback_alloc_bytes,{k}_longest_callback,{k}_longest_ms";

    private static void AppendGroup(StringBuilder line, in PatchSummary s)
    {
        line.Append(CultureInfo.InvariantCulture, $",{s.Calls},{Ms(s.Ticks):F4},{s.Bytes},{Ms(s.ProbeTicks):F4},");
        AppendName(line, s.Time.Mod);
        line.Append(CultureInfo.InvariantCulture, $",{Ms(s.Time.ModTotal):F4},");
        AppendName(line, s.Time.Callback);
        line.Append(CultureInfo.InvariantCulture, $",{s.Time.Calls},{Ms(s.Time.CallbackTotal):F4},");
        AppendName(line, s.Allocation.Mod);
        line.Append(CultureInfo.InvariantCulture, $",{s.Allocation.ModTotal},");
        AppendName(line, s.Allocation.Callback);
        line.Append(CultureInfo.InvariantCulture, $",{s.Allocation.CallbackTotal},");
        AppendName(line, s.Longest.Callback);
        line.Append(CultureInfo.InvariantCulture, $",{Ms(s.Longest.Value):F4}");
    }

    private static void WriteFrame(StreamWriter file, StringBuilder line, in Frame f)
    {
        var c = f.Current;
        var p = f.Previous;
        int collections = c.UnityCollections < 0 ? -1 : c.UnityCollections - p.UnityCollections;
        double pause = (c.PauseTicks - p.PauseTicks) / (double)TimeSpan.TicksPerMillisecond;
        var s = f.Patches;
        line.Clear();
        line.Append(CultureInfo.InvariantCulture,
            $"{f.Number},{Ms(f.End):F3},{Ms(f.Gap):F3},{(f.Late < 0 ? -1 : Ms(f.Late)):F3}," +
            $"{f.FixedTicks},{(f.Focused ? 1 : 0)},{c.Allocated - p.Allocated},{pause:F3}," +
            $"{c.Gen0 - p.Gen0},{c.Gen1 - p.Gen1},{c.Gen2 - p.Gen2},{collections},{c.UnityUsed},{c.UnityMode}," +
            $"{s.Calls},{Ms(s.Ticks):F4},{s.Bytes},");
        AppendName(line, s.Time.Mod);
        line.Append(CultureInfo.InvariantCulture, $",{Ms(s.Time.ModTotal):F4},");
        AppendName(line, s.Time.Callback);
        AppendName(line.Append(','), s.Allocation.Mod);
        line.Append(CultureInfo.InvariantCulture, $",{s.Allocation.ModTotal},");
        AppendName(line, s.Allocation.Callback);
        line.Append(CultureInfo.InvariantCulture,
            $",{s.Time.Calls},{Ms(s.Time.CallbackTotal):F4},{s.Allocation.Calls},{s.Allocation.CallbackTotal},");
        AppendName(line, s.Longest.Mod);
        AppendName(line.Append(','), s.Longest.Callback);
        line.Append(CultureInfo.InvariantCulture, $",{Ms(s.Longest.Value):F4},");
        AppendName(line, s.Largest.Mod);
        AppendName(line.Append(','), s.Largest.Callback);
        line.Append(CultureInfo.InvariantCulture, $",{s.Largest.Value},{f.DroppedCalls},{Ms(s.ProbeTicks):F4},{(p.InRaid ? 1 : 0)}");
        var late = f.Late < 0 ? default : f.LateThread;
        line.Append(CultureInfo.InvariantCulture,
            $",{c.Thread.CpuMsSince(p.Thread):F3},{late.CpuMsSince(p.Thread):F3}," +
            $"{c.Thread.CyclesSince(p.Thread)},{late.CyclesSince(p.Thread)}");
        AppendGroup(line, f.Managed);
        AppendGroup(line, f.Eft);
        line.Append(',').Append(f.DroppedMethods).Append(c.ClrNoGc ? ",1" : ",0");
        file.WriteLine(line);
    }
}
