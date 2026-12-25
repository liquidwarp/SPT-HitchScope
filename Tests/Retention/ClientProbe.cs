using System;
using System.IO;
using BepInEx;
using BepInEx.Unity.IL2CPP;

[BepInPlugin("local.spt.retention.tests", "Retention tests", "1.0.0")]
[BepInDependency(TestTarget.Id)]
public sealed class ClientProbe : BasePlugin
{
    public override void Load()
    {
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "-retention-tests") < 0) return;
        var report = Path.Combine(BepInEx.Paths.GameRootPath, "retention.txt");
        void Write(string line) => File.AppendAllText(report, line + "\n");
        try
        {
            var plugin = IL2CPPChainloader.Instance.Plugins[TestTarget.Id].Instance;
            Retention.Initialize(plugin.GetType().Assembly, Write);
            RetentionTests.Run();
            Retention.Check(Retention.Runs > 0, "No retention checks ran.");
            Write($"PASS  {TestTarget.Id} completed {Retention.Runs} retention checks.");
            Write("COMPLETE");
        }
        catch (Exception error)
        {
            Write(error.ToString());
            Write("FAILED");
        }
    }
}
