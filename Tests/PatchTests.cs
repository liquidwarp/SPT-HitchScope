using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Liquidwarp.HitchScope;
using SPTushonka.Reflection.Patching;
using static Program;

static class PatchTests
{
    internal static void Run()
    {
        string frames = FilePath("patches"), calls = FilePath("patch-calls");
        new ExistingPatch().Enable();
        using var writer = new CsvWriter(frames, calls);
        var session = PatchInstrumentation.Start(Console.WriteLine, writer);
        var meter = session.Meter;
        TestDiscovery(session);
        TestNesting(writer, meter);
        TestWorkerAndExceptions(meter);
        TestOverloads(writer, meter);
        TestAllocations(meter);
        TestOverheadAndCleanup(session);
        Check(writer.Stop() && writer.Error == null && writer.DroppedCalls == 0, "Missing callback data.");
        TestDetails(calls);
        TestWriteFailure(frames);
    }

    private static void TestDiscovery(PatchInstrumentation session)
    {
        var manager = new PatchManager("test.outer", "Outer", autoPatch: false);
        manager.AddPatch(new OuterPatch());
        manager.EnablePatches();
        new InnerPatch().Enable();
        Check(session.Count == 4, $"Early registration found {session.Count} callbacks.");
        session.ScanRegistered([typeof(OuterPatch).Assembly, typeof(InnerPatch).Assembly]);
        Check(session.Count == 5, "Scan must add only the existing callback.");
        Fixture.Existing();
        Check(session.Meter.FinishFrame().Calls == 1, "Existing non-inlined callback missed.");
        Console.WriteLine("PASS early and fallback patch discovery");
    }

    private static void TestNesting(CsvWriter writer, PatchMeter meter)
    {
        Check(Fixture.Outer() == 45, "Return value changed.");
        meter.FinishFrame();
        writer.Record(123, Stopwatch.GetTimestamp(), 0, 0, true, default);
        Check(Fixture.Outer() == 45 && Fixture.Outer() == 45, "Patch chain changed.");
        var totals = meter.FinishFrame();
        writer.Record(124, Stopwatch.GetTimestamp(), 0, 0, true, default, totals);
        Check(totals.Calls == 8 && totals.Bytes >= 16384 && totals.Bytes < 18000, "Nested bytes doubled or original included.");
        Check(totals.Time.Calls == 2 && totals.Allocation.Calls == 2 && totals.Longest.Callback == totals.Time.Callback &&
            totals.Longest.Value < totals.Time.CallbackTotal && totals.Longest.Value > Stopwatch.Frequency / 500 &&
            totals.Largest.Callback == totals.Allocation.Callback && totals.Largest.Value >= 8192 &&
            totals.Largest.Value < 9000 && totals.Allocation.CallbackTotal == 2 * totals.Largest.Value,
            "Individual peaks confused with accumulated leaders.");
        Check(totals.Time.Mod == "Liquidwarp-RecorderTests" && totals.Allocation.Mod == "Liquidwarp-AllocationFixture" &&
            totals.Allocation.ModTotal >= 16384 && totals.Time.ModTotal > Stopwatch.Frequency / 500 &&
            totals.Allocation.Callback == "InnerPatch.Prefix" && totals.Time.Callback == "OuterPatch.Prefix",
            "Incorrect cross-mod attribution.");
        Check(totals.ProbeTicks > 0 && meter.FinishFrame() == default, "Probe timing or interval reset.");
        Console.WriteLine("PASS nested accounting, peaks and raw names");
    }

    private static void TestWorkerAndExceptions(PatchMeter meter)
    {
        var worker = new Thread(() => Fixture.Outer());
        worker.Start();
        worker.Join();
        Check(meter.FinishFrame() == default, "Worker measurements leaked into main thread.");
        InnerPatch.Throw = true;
        try { Fixture.Outer(); throw new Exception("Expected exception from patch."); }
        catch (InvalidOperationException error) when (error.Message == "fixture") { }
        finally { InnerPatch.Throw = false; }
        Check(meter.FinishFrame().Calls > 0, "Failed callback missed.");
        Console.WriteLine("PASS worker exclusion and exception propagation");
    }

    private static void TestOverloads(CsvWriter writer, PatchMeter meter)
    {
        new OverloadedPatch().Enable();
        Check(Fixture.Overloaded(5) == 5, "Overload return value changed.");
        var totals = meter.FinishFrame();
        Check(totals.Calls == 2 && totals.Allocation.Callback == "OverloadedPatch.Measure(System.Int32, System.Int32)",
            $"Overloaded callbacks indistinguishable: {totals.Allocation.Callback}");
        writer.Record(125, Stopwatch.GetTimestamp(), 0, 0, true, default, totals);
    }

    private static void TestDetails(string path)
    {
        int outer = 0, inner = 0;
        bool prefix = false, postfix = false;
        foreach (var row in ReadCsv(path))
        {
            if (row["frame"] == "123")
            {
                if (row["callback"] == "InnerPatch.Prefix" && long.Parse(row["self_alloc_bytes"]) >= 8192) inner++;
                if (row["callback"] == "OuterPatch.Prefix" && long.Parse(row["alloc_bytes"]) >= 8192 &&
                    long.Parse(row["self_alloc_bytes"]) < 8192) outer++;
            }
            prefix |= row["callback"] == "OverloadedPatch.Measure()";
            postfix |= row["callback"] == "OverloadedPatch.Measure(System.Int32, System.Int32)";
        }
        Check(outer == 2 && inner == 2 && prefix && postfix, "Nested or overloaded callback rows missing.");
        Console.WriteLine("PASS nested and overloaded callback details");
    }

    private static void TestAllocations(PatchMeter meter)
    {
        InnerPatch.NoAlloc = true;
        RunHotCalls();
        meter.FinishFrame();
        long before = GC.GetAllocatedBytesForCurrentThread();
        RunHotCalls();
        var hot = meter.FinishFrame();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(hot.Calls == 10000 && hot.Time.Calls == 10000 && hot.Bytes == 0 && hot.Largest == default && allocated == 0,
            $"Hot path: {hot.Calls} calls, {allocated} B allocated, {hot.Bytes} B attributed.");
        Console.WriteLine("PASS 10,000 measured calls without managed allocations");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void RunHotCalls()
    {
        for (int i = 0; i < 10000; i++) InnerPatch.Inner();
    }

    private static void TestOverheadAndCleanup(PatchInstrumentation session)
    {
        new CallerPatch().Enable();
        var measured = Benchmark(session.Meter);
        session.Stop(quitting: false);
        Check(!Harmony.HasAnyPatches(MyModInfo.MOD_GUID), "Recorder patches survived cleanup.");
        var baseline = Benchmark(null);
        InnerPatch.NoAlloc = false;
        Check(Fixture.Outer() == 45 && session.Meter.FinishFrame() == default, "Cleanup affected the mod or left recording active.");
        Console.WriteLine(FormattableString.Invariant(
            $"PASS cleanup. Median for 10,000 nested calls: probes on {measured.Wall:F3} ms, off {baseline.Wall:F3} ms, parent self {measured.Parent:F3} ms, probe work {measured.Probe:F3} ms."));
    }

    private static (double Wall, double Parent, double Probe) Benchmark(PatchMeter? meter)
    {
        var wall = new long[31];
        var parent = new long[31];
        var probes = new long[31];
        for (int i = -25; i < wall.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Fixture.Many();
            long elapsed = Stopwatch.GetTimestamp() - start;
            var summary = meter?.FinishFrame() ?? default;
            if (i < 0) continue;
            wall[i] = elapsed;
            if (meter == null) continue;
            Check(summary.Calls == 10001 && summary.ProbeTicks > 0 &&
                summary.Ticks + summary.ProbeTicks <= elapsed, "Nested probe time double counted.");
            parent[i] = summary.Time.Mod == "Liquidwarp-RecorderTests" ? summary.Time.ModTotal : summary.Ticks - summary.Time.ModTotal;
            probes[i] = summary.ProbeTicks;
        }
        return (Median(wall), Median(parent), Median(probes));

        static double Median(long[] samples)
        {
            Array.Sort(samples);
            return samples[samples.Length / 2] * 1000.0 / Stopwatch.Frequency;
        }
    }

    private static void TestWriteFailure(string path)
    {
        long length = new FileInfo(path).Length;
        using var failed = new CsvWriter(path);
        var session = PatchInstrumentation.Start(Console.WriteLine, failed);
        session.ScanRegistered([typeof(OuterPatch).Assembly, typeof(InnerPatch).Assembly]);
        Check(failed.Stop() && failed.Error is IOException && session.Count > 0, "File conflict or probe setup failed.");
        session.Stop(quitting: false);
        Check(new FileInfo(path).Length == length && !Harmony.HasAnyPatches(MyModInfo.MOD_GUID), "File changed or leftover probes.");
        Console.WriteLine("PASS existing capture preserved and failed session cleaned up");
    }
}

static class Fixture
{
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Existing() { }
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Many() { }
    [MethodImpl(MethodImplOptions.NoInlining)] public static int Overloaded(int value) => value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Outer()
    {
        GC.KeepAlive(new byte[65536]);
        return 42;
    }
}

sealed class ExistingPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() => typeof(Fixture).GetMethod(nameof(Fixture.Existing))!;

    [PatchPostfix]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Postfix() { }
}

sealed class OuterPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() => typeof(Fixture).GetMethod(nameof(Fixture.Outer))!;

    [PatchPrefix]
    private static bool Prefix(out int __state)
    {
        __state = 3;
        Thread.Sleep(5);
        InnerPatch.Inner();
        return true;
    }

    [PatchPostfix]
    private static void Postfix(int __state, ref int __result) => __result += __state;

    [PatchFinalizer]
    private static void Finalizer() { }
}

sealed class OverloadedPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() => typeof(Fixture).GetMethod(nameof(Fixture.Overloaded))!;

    [PatchPrefix]
    private static void Measure() => GC.KeepAlive(new byte[4096]);

    [PatchPostfix]
    private static void Measure(int value, int __result) => GC.KeepAlive(new byte[8192]);
}

sealed class CallerPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() => typeof(Fixture).GetMethod(nameof(Fixture.Many))!;

    [PatchPrefix]
    private static void Prefix() => PatchTests.RunHotCalls();
}
