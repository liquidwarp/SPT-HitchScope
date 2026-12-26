using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Liquidwarp.HitchScope;
using Microsoft.VisualBasic.FileIO;

static class Program
{
    private static readonly DirectoryInfo Temp = Directory.CreateTempSubdirectory("hitchscope-");
    private static readonly long Second = Stopwatch.Frequency;
    private static readonly long Ms = Second / 1000;
    private static readonly Counters First = new(2000, 30000, 2, 1, 0, 7, 2048, 1);
    private static readonly Counters Next = new(3500, 55000, 3, 2, 1, 8, 1024, 1);

    static int Main()
    {
        CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
        try
        {
            TestFrames();
            TestThreadSamples();
            TestMemorySamples();
            TestDelegateSources();
            TestRaidTransitions();
            TestCsvNames();
            TestBatching();
            TestBuffers();
            PatchTests.Run();
            MethodTests.Run();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            foreach (var file in Temp.GetFiles("*.csv")) file.Delete();
            Temp.Delete();
        }
    }

    internal static string FilePath(string name) => Path.Combine(Temp.FullName, name + ".csv");

    internal static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    internal static IEnumerable<Dictionary<string, string>> ReadCsv(string path)
    {
        using var csv = new TextFieldParser(path);
        csv.SetDelimiters(",");
        var names = csv.ReadFields()!;
        while (!csv.EndOfData)
        {
            var fields = csv.ReadFields()!;
            Check(fields.Length == names.Length, "Wrong CSV field count.");
            var row = new Dictionary<string, string>();
            for (int i = 0; i < fields.Length; i++) row.Add(names[i], fields[i]);
            yield return row;
        }
    }

    private static void TestFrames()
    {
        string path = FilePath("frames");
        using var writer = new CsvWriter(path);
        writer.Record(40, Second, 0, 4, true, First);
        var summary = new PatchSummary(4, 30 * Ms, 8192, new ModLeader("A", 15 * Ms, "A.Slow", 2, 8 * Ms),
            new ModLeader("B", 8000, "B.Alloc", 1, 8000), new CallbackPeak("C", "C.Once", 10 * Ms),
            new CallbackPeak("B", "B.Alloc", 8000), 2 * Ms);
        writer.Record(41, Second + 125 * Ms, Second + 31 * Ms, 6, true, Next with { ClrNoGc = true }, summary);
        writer.Record(42, 2 * Second, 0, 0, false, Next);
        writer.Record(43, 3 * Second, 0, 0, false, Counters.Read(-1, -1, -1));
        GC.KeepAlive(new byte[1024 * 1024]);
        GC.Collect();
        writer.Record(44, 4 * Second, 0, 0, false, Counters.Read(-1, -1, -1));

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 3000; i++)
            writer.Record(44 + i, 4 * Second + i, 0, 0, true, Counters.Read(-1, -1, -1));
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "Frame producer allocated.");
        Check(writer.Stop() && writer.Error == null && writer.Dropped == 0, "Frame flush failed.");
        Check(File.ReadAllLines(path).Length == 3005, "Incomplete CSV.");

        using var rows = ReadCsv(path).GetEnumerator();
        Check(rows.MoveNext(), "No frame rows.");
        var first = rows.Current;
        Check(first["frame"] == "40" && first["gap_ms"] == "125.000" && first["end_ms"] == "125.000" &&
            first["update_to_late_ms"] == "31.000" && first["fixed_ticks"] == "6" && first["focused"] == "1", "Frame timing.");
        Check(first["clr_main_alloc_bytes"] == "1500" && first["clr_pause_ms"] == "2.500" &&
            first["clr_gen0"] == "1" && first["clr_gen1"] == "1" && first["clr_gen2"] == "1" &&
            first["unity_collections"] == "1" && first["unity_used_bytes"] == "1024" && first["unity_gc_mode"] == "1" &&
            first["clr_no_gc"] == "1", "GC deltas and closing GC modes.");
        Check(first["top_mod_ms"] == "15.0000" && first["top_time_callback_ms"] == "8.0000" &&
            first["longest_call_mod"] == "C" && first["largest_call_bytes"] == "8000" &&
            first["top_alloc_callback"] == "B.Alloc" && first["patch_probe_ms"] == "2.0000", "Patch metrics.");
        Check(rows.MoveNext() && rows.Current["update_to_late_ms"] == "-1.000" && rows.Current["focused"] == "0" &&
            rows.Current["patch_calls"] == "0" && rows.Current["longest_call_mod"] == "" &&
            rows.Current["clr_no_gc"] == "0", "Stale counters.");
        Check(rows.MoveNext() && rows.MoveNext() && long.Parse(rows.Current["clr_main_alloc_bytes"]) >= 1024 * 1024 &&
            int.Parse(rows.Current["clr_gen2"]) > 0 && rows.Current["unity_collections"] == "-1", "Real GC or missing Unity counter.");
        Console.WriteLine("PASS frame accounting, GC, summary format and allocation-free recording");
    }

    private static void TestThreadSamples()
    {
        string path = FilePath("cpu");
        using var writer = new CsvWriter(path);
        var first = First with { Thread = new ThreadSample(100000, 1000) };
        var next = Next with { Thread = new ThreadSample(370000, 9000) };
        writer.Record(1, Second, 0, 0, true, first);
        writer.Record(2, Second + 117 * Ms, Second + 110 * Ms, 5, true, next,
            lateThread: new ThreadSample(300000, 7000));
        writer.Record(3, 2 * Second, 0, 0, true, next, lateThread: new ThreadSample(400000, 12000));
        writer.Record(4, 3 * Second, 0, 0, true, First);
        writer.Record(5, 4 * Second, 0, 0, true, first);
        writer.Record(6, 5 * Second, 0, 0, true, first with { Thread = new ThreadSample(-1, 2000) });
        Check(writer.Stop() && writer.Error == null, "CPU writer failed.");
        var rows = new List<Dictionary<string, string>>(ReadCsv(path));
        Check(rows[0]["main_cpu_ms"] == "27.000" && rows[0]["update_to_late_cpu_ms"] == "20.000" &&
            rows[0]["main_cycles"] == "8000" && rows[0]["update_to_late_cycles"] == "6000", "CPU delta or units.");
        Check(rows[1]["main_cpu_ms"] == "0.000" && rows[1]["update_to_late_cpu_ms"] == "-1.000" &&
            rows[1]["update_to_late_cycles"] == "-1", "Stale LateUpdate CPU sample.");
        Check(rows[2]["main_cycles"] == "-1" && rows[3]["main_cpu_ms"] == "-1.000" &&
            rows[4]["main_cpu_ms"] == "-1.000" && rows[4]["main_cycles"] == "1000", "Missing CPU reading.");
        if (OperatingSystem.IsWindows())
        {
            var start = ThreadSample.Read();
            Thread.Sleep(100);
            var slept = ThreadSample.Read();
            long end = Stopwatch.GetTimestamp() + Second / 10;
            while (Stopwatch.GetTimestamp() < end) Thread.SpinWait(100);
            var busy = ThreadSample.Read();
            Check(slept.CpuMsSince(start) >= 0 && busy.CpuMsSince(slept) > slept.CpuMsSince(start) &&
                busy.CyclesSince(slept) > slept.CyclesSince(start), "Windows thread CPU counters.");
            Console.WriteLine(FormattableString.Invariant(
                $"PASS main CPU over 100 ms sleep {slept.CpuMsSince(start):F2} ms vs spin {busy.CpuMsSince(slept):F2} ms"));
        }
    }

    private static void TestMemorySamples()
    {
        GC.Collect();
        var before = MemorySample.Read();
        var worker = new Thread(() => GC.KeepAlive(new byte[2 * 1024 * 1024]));
        worker.Start();
        worker.Join();
        var after = MemorySample.Read();
        Check(after.ClrTotalAllocated - before.ClrTotalAllocated >= 1024 * 1024,
            "All-thread allocation counter missed a worker allocation.");
        Check(after.ClrGcIndex > 0 && after.ClrCommitted > 0, "Missing heap commit after a collection.");
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();
            Check(after.WorkingSet > 0 && Math.Abs(after.WorkingSet - process.WorkingSet64) < 16 * 1024 * 1024 &&
                after.PrivateBytes > 0 && Math.Abs(after.PrivateBytes - process.PrivateMemorySize64) < 16 * 1024 * 1024 &&
                after.AvailablePhysical > 0, "Unexpected Windows memory readings.");
        }

        if (GC.TryStartNoGCRegion(16 * 1024 * 1024))
        {
            try
            {
                int count = GC.CollectionCount(0);
                Check(Counters.Read(0, 0, 1).ClrNoGc, "Missing active CoreCLR no-GC region.");
                for (int i = 0; i < 100; i++) MemorySample.Read();
                Check(GC.CollectionCount(0) == count, "Memory sampling triggered a collection.");
            }
            finally { GC.EndNoGCRegion(); }
            Check(!Counters.Read(0, 0, 0).ClrNoGc, "CoreCLR no-GC state persisted after it ended.");
            Console.WriteLine("PASS memory sampling preserved a CoreCLR no-GC region");
        }

        string path = FilePath("memory-empty");
        using var writer = new CsvWriter(FilePath("empty"), memoryPath: path);
        Check(writer.Stop() && writer.Error == null && File.ReadAllLines(path).Length == 1,
            "Memory samples need a first Update.");
        Console.WriteLine("PASS process and system memory, managed heap and worker allocations");
    }

    private sealed class OldReference(Delegate callback)
    {
        public readonly Delegate ReferencedDelegate = callback;
    }

    private static void TestDelegateSources()
    {
        foreach (bool legacy in new[] { true, false })
        {
            string path = FilePath(legacy ? "wrapper" : "handle");
            Action callback = TestDelegateSources;
            object reference = legacy ? new OldReference(callback) : new object();
            using var nextScan = new ManualResetEventSlim();
            int scans = 0;
            IEnumerable<object> Live()
            {
                if (++scans == 2) nextScan.Set(); // First snapshot has been flushed.
                yield return reference;
            }

            var recorder = new RetentionRecorder(path, Live, _ => true, reference.GetType());
            try
            {
                Check(recorder.DelegatesOnWrappers == legacy, "Wrong delegate source.");
                // The old layout must read the field even if the handle map has unrelated data.
                recorder.Delegates[1] = legacy ? ((Action)TestFrames).Method : callback.Method;
                recorder.Update(Second, false, false, false);
                recorder.Update(2 * Second, false, false, true);
                Check(nextScan.Wait(3000), "Retention worker did not finish the first scan.");
            }
            finally { Check(recorder.Stop() && recorder.Error == null, "Retention worker failed."); }
            var rows = new List<Dictionary<string, string>>(ReadCsv(path));
            var baseline = rows.FindAll(row => row["phase"] == "startup");
            var method = baseline.Find(row => row["kind"] == "delegate");
            Check(baseline.Count == 3 && method?["count"] == "1" && method["name"].Contains(nameof(TestDelegateSources)),
                "Missing or double-counted callback.");
        }
        Console.WriteLine("PASS wrapper-owned and handle-owned delegate counts");
    }

    private static void TestRaidTransitions()
    {
        string path = FilePath("raid-transitions");
        using var writer = new CsvWriter(path);
        writer.Record(1, Second, 0, 0, true, First);
        writer.Record(2, 2 * Second, 0, 0, true, Counters.Read(0, 0, 1, inRaid: true));
        writer.Record(3, 3 * Second, 0, 0, true, Next);
        writer.Record(4, 4 * Second, 0, 0, true, Next);
        Check(writer.Stop() && writer.Error == null, "Raid transition CSV flush failed.");
        var rows = new List<Dictionary<string, string>>(ReadCsv(path));
        Check(rows.Count == 3 && rows[0]["in_raid"] == "0" && rows[1]["in_raid"] == "1" &&
            rows[2]["in_raid"] == "0", "Raid state must match the opening Update.");
        Console.WriteLine("PASS raid entry and exit interval labels");
    }

    private static void TestCsvNames()
    {
        const string name = "Callback(\"One\", Two)";
        string frames = FilePath("quoted"), calls = FilePath("quoted-calls");
        using var writer = new CsvWriter(frames, calls);
        writer.Record(1, Second, 0, 0, true, First);
        writer.RecordCall(Second, Ms, 0, Ms, 0, "A,B", name);
        writer.Record(2, Second + Ms, 0, 0, true, Next,
            new PatchSummary(1, Ms, 0, new ModLeader("A,B", Ms, name, 1, Ms), default));
        Check(writer.Stop(), "CSV flush timed out.");
        using var frameRows = ReadCsv(frames).GetEnumerator();
        using var callRows = ReadCsv(calls).GetEnumerator();
        Check(frameRows.MoveNext() && frameRows.Current["top_time_mod"] == "A,B" &&
            frameRows.Current["top_time_callback"] == name, "Escaping frame names.");
        Check(callRows.MoveNext() && callRows.Current["mod"] == "A,B" &&
            callRows.Current["callback"] == name, "Escaping detail names.");
        Console.WriteLine("PASS CSV round trip for commas and quotes");
    }

    private static void TestBatching()
    {
        string frames = FilePath("batch"), calls = FilePath("batch-calls"), memory = FilePath("batch-memory");
        using var writer = new CsvWriter(frames, calls, 1000, 16384, memoryPath: memory);
        writer.RecordCall(0, Ms, 16384, Ms, 16384, "A", "BeforeBaseline");
        long start = Stopwatch.GetTimestamp();
        writer.Record(1, start, 0, 0, true, First);
        writer.RecordCall(start, Ms - 1, 16383, Ms - 1, 16383, "A", "BelowBoth");
        writer.RecordCall(start + Ms, Ms, 0, Ms, 0, "A", "TimeOnly");
        writer.RecordCall(start + 3 * Ms, Ms / 2, 16384, Ms / 2, 16384, "B", "BytesOnly");
        writer.Record(2, start + Second, 0, 0, true, Next);
        var clock = Stopwatch.StartNew();
        while ((!HasRow(frames) || !HasRow(calls)) && clock.ElapsedMilliseconds < 8000)
            Thread.Sleep(50);
        Check(clock.ElapsedMilliseconds is >= 4900 and < 8000, "Unexpected flush interval.");
        Check(HasRow(memory), "Missing memory batch during a frame stall.");
        writer.RecordCall(start + Second, 2 * Ms, 32000, Ms, 100, "C", "Both");
        writer.Record(3, Stopwatch.GetTimestamp(), 0, 0, true, Next);
        Check(writer.Stop() && File.ReadAllLines(frames).Length == 3, "Shutdown flush failed.");
        var samples = new List<Dictionary<string, string>>(ReadCsv(memory));
        Check(samples.Count >= 5, "Missing periodic or shutdown sample.");
        double previous = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            var row = samples[i];
            double elapsed = double.Parse(row["elapsed_ms"], CultureInfo.InvariantCulture);
            Check(elapsed >= previous && (i == samples.Count - 1 || elapsed - previous is >= 900 and < 1800),
                "Memory timestamp or sample interval.");
            Check(long.Parse(row["clr_total_alloc_bytes"]) > 0 && long.Parse(row["clr_committed_bytes"]) > 0 &&
                long.Parse(row["clr_gc_index"]) > 0 && row.ContainsKey("process_working_set_bytes") &&
                row.ContainsKey("process_private_bytes") && row.ContainsKey("system_available_physical_bytes"),
                "Memory CSV values.");
            previous = elapsed;
        }
        Check(previous >= 4900, "Missing final memory sample.");
        Console.WriteLine("PASS one-second memory sampling on the frame clock during a stalled Update");
        var details = new List<Dictionary<string, string>>(ReadCsv(calls));
        Check(details.Count == 3 && details[0]["callback"] == "TimeOnly" && details[0]["start_ms"] == "1.0000" &&
            details[1]["callback"] == "BytesOnly" && details[1]["frame"] == "1" &&
            details[2]["callback"] == "Both" && details[2]["frame"] == "2" &&
            details[2]["self_ms"] == "1.0000" && details[2]["self_alloc_bytes"] == "100", "Detail filter or frame mismatch.");
        Console.WriteLine("PASS thresholds, five-second batching and shutdown");

        static bool HasRow(string path)
        {
            if (!File.Exists(path)) return false;
            using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return reader.ReadLine() != null && reader.ReadLine() != null;
        }
    }

    private static void TestBuffers()
    {
        var ring = new RingBuffer<int>(3);
        Check(ring.TryWrite(1) && ring.TryWrite(2) && !ring.TryWrite(3), "Full buffer.");
        var observed = new List<int>();
        ring.Drain(observed.Add);
        Check(ring.TryWrite(4) && ring.TryWrite(5), "Wraparound.");
        ring.Drain(observed.Add);
        Check(string.Join(",", observed) == "1,2,4,5" && ring.Dropped == 1, "Ring order or drops.");

        string frames = FilePath("burst"), calls = FilePath("burst-calls");
        using var writer = new CsvWriter(frames, calls);
        writer.Record(7, Second, 0, 0, true, First);
        writer.RecordCall(Second, Ms / 2 - 1, 4095, 0, 0, "A", "Below");
        writer.RecordCall(Second, Ms / 2, 0, Ms / 2, 0, "A", "Duration");
        WriteBurst(writer, 15000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        WriteBurst(writer, 17800);
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "Detail producer allocated.");
        writer.Record(8, Second * 2, 0, 0, true, Next);
        writer.Record(9, Second * 3, 0, 0, true, Next);
        Check(writer.Stop() && writer.Error == null && writer.Dropped == 0, "Independent frame buffer stalled.");
        var rows = new List<Dictionary<string, string>>(ReadCsv(frames));
        Check(writer.DroppedCalls == 34 && rows[0]["dropped_calls"] == "34" && rows[1]["dropped_calls"] == "0", "Drop accounting.");
        using var details = ReadCsv(calls).GetEnumerator();
        Check(File.ReadAllLines(calls).Length == 32768 && details.MoveNext() && details.Current["callback"] == "Duration" &&
            details.MoveNext() && details.Current["callback"] == "Allocation", "Default thresholds or buffer contents.");
        Console.WriteLine("PASS wraparound, overflow and allocation-free detail recording");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteBurst(CsvWriter writer, int count)
    {
        for (int i = 0; i < count; i++)
            writer.RecordCall(Second + i, 1, 4096, 1, 4096, "A", "Allocation");
    }
}
