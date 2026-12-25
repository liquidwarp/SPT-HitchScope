using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Il2CppInterop.Runtime;
using Liquidwarp.HitchScope;
using static Program;

// Match the managed field layout without loading native game libraries.
namespace Il2CppInterop.Runtime
{
    internal static class DelegateSupport
    {
        internal sealed class Il2CppToMonoDelegateReference(Delegate callback)
        {
            public readonly Delegate ReferencedDelegate = callback;
        }
    }

    internal sealed class ManagedEnumerator(object iterator)
    {
        private readonly object enumerator = iterator;
    }
}

internal static class RetentionTests
{
    private sealed class Component;
    private sealed class Steps;
    private static void Handler(int first, int second) { }

    private static void WaitFor(string path, string text)
    {
        Check(SpinWait.SpinUntil(() =>
        {
            if (!File.Exists(path)) return false;
            using var file = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return file.ReadToEnd().Contains(text);
        }, 5000), $"Missing retention event {text}.");
    }

    internal static void Run()
    {
        string path = FilePath("retention");
        long start = Stopwatch.GetTimestamp(), second = Stopwatch.Frequency;
        var callback = new DelegateSupport.Il2CppToMonoDelegateReference((Action<int, int>)Handler);
        object[] live = [callback, new ManagedEnumerator(new Steps()), new Component()];
        int scans = 0;
        var writer = new RetentionRecorder(path, () =>
        {
            Interlocked.Increment(ref scans);
            return live;
        }, type => type == typeof(Component));
        writer.Update(start, false, false, false);
        WaitFor(path, ",startup,iterator,");
        live = [callback, callback];
        writer.Update(start + second, false, true, false);
        WaitFor(path, ",loading,iterator,");
        writer.Update(start + 2 * second, true, false, false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) writer.Update(start + 2 * second + i, true, false, false);
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "Steady raid retention checks allocated.");
        writer.AssetUnload(start + 3 * second, 500, second / 8);
        writer.Update(start + 4 * second, false, false, false);
        WaitFor(path, ",raid_end,total,");
        live = [];
        writer.Update(start + 5 * second, false, false, true);
        WaitFor(path, ",menu,delegate,");
        Check(writer.Stop() && writer.Error == null && writer.Dropped == 0 && scans == 4, "Retention scan scheduling.");

        var rows = new List<Dictionary<string, string>>(ReadCsv(path));
        Dictionary<string, string> Row(string phase, string kind) =>
            rows.Find(r => r["phase"] == phase && r["kind"] == kind) ?? throw new Exception($"Missing {phase} {kind}.");
        var handler = Row("startup", "delegate");
        Check(handler["assembly"] == typeof(RetentionTests).Assembly.GetName().Name &&
            handler["name"].Contains("Handler") && handler["name"].Contains(',') && handler["delta"] == "", "Delegate identity.");
        Check(Row("startup", "injected")["count"] == "1" && Row("startup", "iterator")["name"].EndsWith("+Steps"),
            "Missing injected object or iterator.");
        Check(Row("loading", "iterator")["delta"] == "-1" && Row("loading", "delegate")["delta"] == "1" &&
            Row("raid_end", "delegate")["delta"] == "0" && Row("menu", "delegate")["delta"] == "-2", "Retention deltas.");
        var roots = Row("asset_unload", "roots");
        Check(roots["prepare_ms"] == "125.000" && roots["root_count"] == "500" && roots["raid"] == "1" &&
            roots["elapsed_ms"] == "3000.000" && Row("raid_start", "boundary")["count"] == "", "Root event alignment.");
        Check(Row("menu", "total")["count"] == "0" && Row("startup", "total")["count"] == "3", "Overlapping categories.");
        Console.WriteLine("PASS retention attribution, deltas, raid boundaries, root timing and allocation-free active frames");

        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        string stalled = FilePath("interrupted");
        var slow = new RetentionRecorder(stalled, () =>
        {
            entered.Set();
            resume.Wait(5000);
            return new object[] { callback };
        }, null);
        slow.Update(start, false, false, false);
        Check(entered.Wait(5000), "No worker scan.");
        slow.Update(start + second, true, false, false);
        for (int i = 0; i < 80; i++) slow.AssetUnload(start + second + i, i, 0);
        resume.Set();
        Check(slow.Stop() && slow.Error == null && slow.Dropped > 0, "Unbounded retention backlog.");
        string contents = File.ReadAllText(stalled);
        Check(contents.Contains(",cancelled,") && !contents.Contains(",total,"), "Published partial snapshot.");
        Console.WriteLine("PASS interrupted scans and bounded retention queue");

        string partial = FilePath("roots-only");
        var timing = new RetentionRecorder(partial, null, null);
        timing.Update(start, false, false, false);
        timing.AssetUnload(start + second, -1, second / 4);
        Check(timing.Stop() && timing.Error == null, "Missing cache stopped root timing.");
        var only = new List<Dictionary<string, string>>(ReadCsv(partial));
        Check(only.Count == 1 && only[0]["root_count"] == "-1" && only[0]["prepare_ms"] == "250.000",
            "Unavailable counters must not appear as zero.");
        var failed = new RetentionRecorder(partial, null, null);
        Check(failed.Stop() && failed.Error is IOException && File.ReadAllLines(partial).Length == 2,
            "Failed diagnostic should leave an existing recording intact.");
        Console.WriteLine("PASS missing interop counters, shutdown flush and isolated retention write failure");
    }
}
