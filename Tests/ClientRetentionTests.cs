using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using EFT.InventoryLogic;
using Liquidwarp.HitchScope;
using static Retention;

// The probe runs synchronously during startup, before the first frame.
internal static class RetentionTests
{
    internal static void Run()
    {
        var type = typeof(Plugin).Assembly.GetType("Liquidwarp.HitchScope.RetentionProbe", true)!;
        var probe = type.GetField("_current", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)
            ?? throw new InvalidOperationException("HitchScope did not start the retention recorder.");
        var update = type.GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Action<long, bool, bool>>(probe);
        var directory = Path.Combine(BepInEx.Paths.BepInExRootPath, "HitchScope");
        int raid = 0;
        AssertGrowth("HitchScope raid-end scans", () =>
        {
            // Keep an identifiable real wrapper alive just until the worker has
            // counted it. A retained snapshot would then keep its owner alive.
            var context = Bare<ItemContext>();
            TrackOwner(context);
            TrackWrapper(context);
            update(Stopwatch.GetTimestamp(), true, false);
            update(Stopwatch.GetTimestamp(), false, false);
            string row = $",{++raid},raid_end,wrapper,\"Assembly-CSharp\",\"EFT.InventoryLogic.ItemContext\",";
            Check(SpinWait.SpinUntil(() => Recorded(directory, row), 5000),
                $"Missing ItemContext in completed snapshot for synthetic raid {raid}.");
            GC.KeepAlive(context);
        }, iterations: 5);
    }

    private static bool Recorded(string directory, string row)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "retention-*.csv"))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file);
            while (reader.ReadLine() is { } line)
                if (line.Contains(row, StringComparison.Ordinal) && !line.Contains(row + "0,", StringComparison.Ordinal))
                    return true;
        }
        return false;
    }
}
