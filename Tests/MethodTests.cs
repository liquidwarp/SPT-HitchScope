using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Liquidwarp.HitchScope;
using static Program;

// The window delegate is bound before the startup scan, then called both
// synchronously from OnGUI and independently by a simulated UI event.
namespace BetterBepInEx
{
    internal abstract class Behaviour;

    internal sealed class MenuHost : Behaviour
    {
        internal readonly MenuWindow Window = new();
        private readonly Skin _skin = new();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void OnGUI()
        {
            _skin.Build(1f, null, default);
            Window.Draw(2);
        }
    }

    internal sealed class Skin
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Build(float scale, object? font, int options) => GC.KeepAlive(new byte[128]);
    }

    internal sealed class MenuWindow
    {
        internal readonly Action<int> Draw;
        internal int RowCount;
        internal MenuWindow() => Draw = DrawWindow;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DrawWindow(int id)
        {
            DrawSidebar();
            DrawContent();
            if (id < 0) throw new InvalidOperationException("fixture");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DrawSidebar() => GC.KeepAlive(new byte[256]);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DrawContent()
        {
            for (int i = 0; i < 10; i++) DrawRow(i);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void DrawRow(int index) => RowCount++;
        private void DrawBackdrop(int id) { }
        private void DrawPopup(int id) { }
        public void Ambiguous() { }
        public void Ambiguous(int value) { }
    }
}

internal static class GridStages
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Apply(int item) => TryGet(item, out int value) ? value : 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryGet(int item, out int value)
    {
        if (item > 0) GC.KeepAlive(new byte[256]);
        value = item + 1;
        return item > 0;
    }

    internal static T Generic<T>(T item) => item;
}

internal static class MethodTests
{
    internal static void Run()
    {
        var host = new BetterBepInEx.MenuHost();
        var assembly = host.GetType().Assembly;
        string prefix = assembly.GetName().Name + ":";
        string targets = PatchInstrumentation.DefaultTargets.Replace("BetterBepInEx:", prefix);
        string path = FilePath("methods"), frames = FilePath("method-frames"), calls = FilePath("method-calls");
        using var writer = new CsvWriter(frames, calls, int.MaxValue, int.MaxValue, path);
        var warnings = new List<string>();
        var session = PatchInstrumentation.Start(warnings.Add, writer, patches: false);
        try
        {
            session.ScanManaged([assembly], typeof(BetterBepInEx.Behaviour), targets);
            // The test assembly also contains an ordinary coroutine, discovered independently.
            int count = session.Count;
            session.ScanManaged([assembly], typeof(BetterBepInEx.Behaviour), targets);
            Check(session.Count == count && session.TargetCount == 8 && warnings.Count == 0,
                $"Expected eight selected probes, got {session.TargetCount}. {string.Join(", ", warnings)}");
            session.ScanManaged([assembly], typeof(BetterBepInEx.Behaviour),
                $"invalid, {prefix}Missing.Method, {prefix}BetterBepInEx.MenuWindow.Ambiguous, Missing:Plugin.Draw");
            Check(warnings.Count == 3 && session.Count == count, "Optional plugin or invalid target handling");

            void Close(int frame)
            {
                session.Meter.FinishFrame(out var managed, out _);
                writer.Record(frame, Stopwatch.GetTimestamp(), 0, 0, true, default, managed: managed);
            }

            host.OnGUI();
            Close(400);
            host.OnGUI();
            host.Window.Draw(1);
            Close(401);
            var worker = new Thread(() => host.Window.Draw(3));
            worker.Start();
            worker.Join();
            Close(402);
            try { host.Window.Draw(-1); throw new Exception("Window exception swallowed"); }
            catch (InvalidOperationException error) when (error.Message == "fixture") { }
            host.Window.Draw(1);
            Close(403);

            DrawMany(host.Window);
            Close(404);
            long before = GC.GetAllocatedBytesForCurrentThread();
            DrawMany(host.Window);
            Close(405);
            Check(GC.GetAllocatedBytesForCurrentThread() == before, "Targeted method accounting allocated");
        }
        finally { session.Stop(quitting: false); }
        Check(writer.Stop() && writer.Error == null && writer.DroppedMethods == 0, "Method writer failed");
        Check(File.ReadAllLines(calls).Length == 1, "Method totals changed callback thresholds");
        var data = new Dictionary<string, Dictionary<string, string>>();
        foreach (var row in ReadCsv(path))
            data.Add(row["frame"] + "/" + row["callback"], row);
        var window = data["400/BetterBepInEx.MenuWindow.DrawWindow"];
        var sidebar = data["400/BetterBepInEx.MenuWindow.DrawSidebar"];
        var skin = data["400/BetterBepInEx.Skin.Build"];
        var rows = data["400/BetterBepInEx.MenuWindow.DrawRow"];
        Check(window["calls"] == "2" && window["outer_calls"] == "1" && rows["calls"] == "20" &&
            rows["outer_calls"] == "0" && skin["calls"] == "1", "Nested and deferred delegate counts");
        Check(long.Parse(sidebar["self_alloc_bytes"]) >= 512 && long.Parse(skin["self_alloc_bytes"]) >= 128 &&
            long.Parse(window["alloc_bytes"]) >= 512 && long.Parse(window["self_alloc_bytes"]) < 512,
            "Window charged for child allocations");
        var frame = new List<Dictionary<string, string>>(ReadCsv(frames))[0];
        long bytes = 0;
        foreach (var row in data.Values)
        {
            Check(row["frame"] != "401" && row["mod"] == assembly.GetName().Name, "Worker or assembly mismatch");
            if (row["frame"] == "400") bytes += long.Parse(row["self_alloc_bytes"]);
        }
        Check(bytes == long.Parse(frame["managed_alloc_bytes"]) && frame["managed_calls"] == "28",
            "Selected methods counted twice or frame totals incomplete");
        Check(data["402/BetterBepInEx.MenuWindow.DrawWindow"]["outer_calls"] == "2" &&
            data["404/BetterBepInEx.MenuWindow.DrawRow"]["calls"] == "10000", "Exception cleanup or interval reset");
        Console.WriteLine("PASS managed targets, pre-bound delegates, subthreshold rows, self totals and zero hot allocations");
        TestStaticTargets();
        TestOverflow();
    }

    private static void TestStaticTargets()
    {
        var assembly = typeof(GridStages).Assembly;
        string prefix = assembly.GetName().Name + ":";
        string path = FilePath("static-methods");
        using var writer = new CsvWriter(FilePath("static-frames"), methodPath: path);
        var warnings = new List<string>();
        var session = PatchInstrumentation.Start(warnings.Add, writer, patches: false);
        try
        {
            session.ScanManaged([assembly], typeof(BetterBepInEx.Behaviour), "");
            int before = session.Count;
            Check(session.TargetCount == 0, "Static helpers must be opt-in");
            session.ScanManaged([assembly], typeof(BetterBepInEx.Behaviour), PatchInstrumentation.DefaultTargets);
            Check(session.Count == before && session.TargetCount == 0 && warnings.Count == 0,
                "Absent default plugins should be ignored");
            session.ScanManaged([assembly], typeof(BetterBepInEx.Behaviour),
                $"{prefix}GridStages.TryGet, {prefix}GridStages.Missing, {prefix}GridStages.Apply, {prefix}GridStages.Apply, " +
                $"{prefix}GridStages.Generic, {prefix}ExistingPatch.Postfix");
            Check(session.Count == before + 2 && session.TargetCount == 2 && warnings.Count == 3 &&
                warnings.Exists(message => message.Contains("GridStages.Missing")),
                $"Expected two selected static helpers. {string.Join(", ", warnings)}");

            writer.Record(500, Stopwatch.GetTimestamp(), 0, 0, true, default);
            Check(GridStages.Apply(7) == 8 && GridStages.Apply(0) == 0, "Static result or out value changed");
            var patches = session.Meter.FinishFrame(out var managed, out var eft);
            Check(patches == default && managed.Calls == 4 && eft == default, "Wrong static helper accounting");
            writer.Record(501, Stopwatch.GetTimestamp(), 0, 0, true, default, managed: managed);
        }
        finally { session.Stop(quitting: false); }
        Check(writer.Stop() && writer.Error == null, "Static method writer failed");
        var data = new Dictionary<string, Dictionary<string, string>>();
        foreach (var row in ReadCsv(path)) data.Add(row["callback"], row);
        var parent = data["GridStages.Apply"];
        var child = data["GridStages.TryGet"];
        Check(parent["calls"] == "2" && parent["outer_calls"] == "2" && child["calls"] == "2" &&
            child["outer_calls"] == "0", "Static helper nesting");
        Check(long.Parse(child["self_alloc_bytes"]) >= 256 && long.Parse(parent["self_alloc_bytes"]) < 256 &&
            long.Parse(parent["alloc_bytes"]) >= 256, "Static child allocations counted twice");
        Console.WriteLine("PASS opt-in static helpers, private out parameters, duplicate and patch exclusion, nested costs");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DrawMany(BetterBepInEx.MenuWindow window)
    {
        for (int i = 0; i < 10000; i++) window.DrawRow(i);
    }

    private static void TestOverflow()
    {
        string path = FilePath("overflow-methods"), frames = FilePath("method-drops");
        using var writer = new CsvWriter(frames, methodPath: path);
        var callback = new PatchMeter.Callback(new PatchMeter.Mod("Mod", CallKind.Managed), "Draw", true);
        writer.Record(1, 1, 0, 0, true, default);
        for (int i = 0; i < 16385; i++) writer.RecordMethod(callback, callback.Totals!);
        writer.Record(2, 2, 0, 0, true, default);
        writer.Record(3, 3, 0, 0, true, default);
        Check(writer.Stop() && writer.Error == null && writer.DroppedMethods == 2, "Method overflow count");
        var rows = new List<Dictionary<string, string>>(ReadCsv(frames));
        Check(rows[0]["dropped_methods"] == "2" && rows[1]["dropped_methods"] == "0" &&
            rows[0]["dropped_calls"] == "0", "Method drops leaked between frames or queues");
        using var empty = new CsvWriter(FilePath("empty-frame"), methodPath: FilePath("empty-method"));
        Check(empty.Stop() && empty.Error == null && !File.Exists(FilePath("empty-method")), "Empty method file created");
        Console.WriteLine("PASS independent method overflow accounting and no file without active targets");
    }
}
