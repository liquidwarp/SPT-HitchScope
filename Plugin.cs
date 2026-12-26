using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Comfort.Common;
using EFT;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Scripting;

namespace Liquidwarp.HitchScope;

[BepInPlugin(MyModInfo.MOD_GUID, MyModInfo.MOD_NAME, MyModInfo.MOD_VERSION)]
public sealed class Plugin : BasePlugin
{
    public override void Load()
    {
        var directory = Path.Combine(BepInEx.Paths.BepInExRootPath, "HitchScope");
        Directory.CreateDirectory(directory);
        var stamp = FormattableString.Invariant($"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}Z.csv");
        var patches = Config.Bind("Recording", "MeasureHarmonyPatches", true,
            "Time main-thread Harmony callbacks and count .NET allocations. Restart to apply.");
        var managed = Config.Bind("Recording", "MeasureManagedUpdates", true,
            "Time plugin Unity messages and managed coroutine steps. Restart to apply.");
        var methods = Config.Bind("Recording", "ManagedMethodTargets", PatchInstrumentation.DefaultTargets,
            "Comma-separated Assembly:Namespace.Type.Method entries. Records per-frame totals for unique instance or static " +
            "methods of loaded plugins. Requires MeasureManagedUpdates. Clear to disable. Restart to apply.");
        var eft = Config.Bind("Recording", "MeasureEftUpdates", true,
            "Time selected EFT world, AI and movement methods. Restart to apply.");
        var retention = Config.Bind("Recording", "MeasureInteropRetention", true,
            "Count live IL2CPP wrappers outside active raids and time asset-unload root preparation. Restart to apply.");
        var minUs = Config.Bind("Recording", "DetailMinMicroseconds", 500,
            new ConfigDescription("Log calls lasting at least this many microseconds. Restart to apply.",
                new AcceptableValueRange<int>(1, int.MaxValue)));
        var minBytes = Config.Bind("Recording", "DetailMinBytes", 4096,
            new ConfigDescription("Also log calls allocating at least this many .NET bytes. Restart to apply.",
                new AcceptableValueRange<int>(1, int.MaxValue)));
        var frames = Path.Combine(directory, "frames-" + stamp);
        var memory = Path.Combine(directory, "memory-" + stamp);
        var calls = patches.Value || managed.Value || eft.Value ? Path.Combine(directory, "callbacks-" + stamp) : null;
        var totals = managed.Value && !string.IsNullOrWhiteSpace(methods.Value) ? Path.Combine(directory, "methods-" + stamp) : null;
        AddComponent<FrameRecorder>().StartRecording(frames, memory, calls, totals, Log, minUs.Value, minBytes.Value,
            patches.Value, managed.Value, eft.Value, managed.Value ? methods.Value : string.Empty,
            retention.Value ? Path.Combine(directory, "retention-" + stamp) : null);
        Log.LogInfo($"Recording BepInEx/HitchScope/frames-{stamp} and memory-{stamp}");
    }
}

public sealed class FrameRecorder(IntPtr pointer) : MonoBehaviour(pointer)
{
    private CsvWriter? _writer;
    private RetentionProbe? _retention;
    private bool _scanPatches, _measurePatches, _measureManaged, _measureEft;
    private string _methodTargets = string.Empty;
    private PatchInstrumentation? _patches;
    private ManualLogSource _log = null!;
    private long _late;
    private ThreadSample _lateThread;
    private int _fixedTicks;
    private bool _focused;
    private Func<int> _collections = null!, _mode = null!;
    private Func<long> _used = null!;

    [HideFromIl2Cpp]
    internal void StartRecording(string path, string memory, string? calls, string? totals, ManualLogSource log, int minUs, int minBytes,
        bool patches, bool managed, bool eft, string methodTargets, string? retentionPath)
    {
        _log = log;
        _focused = Application.isFocused;
        _collections = Probe("unity_collections", () => Il2CppSystem.GC.CollectionCount(0), -1);
        _used = Probe("unity_used_bytes", () => Profiler.GetMonoUsedSizeLong(), -1L);
        _mode = Probe("unity_gc_mode", () => (int)GarbageCollector.GCMode, -1);
        _methodTargets = methodTargets;
        _writer = new CsvWriter(path, calls, minUs, minBytes, totals, memory);
        if (retentionPath != null)
        {
            try
            {
                _retention = new RetentionProbe(retentionPath, message => log.LogWarning(message));
                log.LogInfo($"Recording BepInEx/HitchScope/{Path.GetFileName(retentionPath)}");
            }
            catch (Exception error) { log.LogWarning($"Retention recording unavailable ({error.GetType().Name})."); }
        }
        if (calls != null)
        {
            _measurePatches = patches;
            _measureManaged = managed;
            _measureEft = eft;
            _patches = PatchInstrumentation.Start(message => _log.LogWarning(message), _writer, patches);
            _scanPatches = true;
        }
    }

    // Some release builds expose interop wrappers for unavailable native calls.
    [HideFromIl2Cpp]
    private Func<T> Probe<T>(string name, Func<T> read, T missing)
    {
        try
        {
            read();
            return read;
        }
        catch (Exception error)
        {
            _log.LogWarning($"{name} unavailable ({error.GetType().Name}). Recording -1.");
            return () => missing;
        }
    }

    private void OnApplicationFocus(bool focused) => _focused = focused;
    private void FixedUpdate() => _fixedTicks++;
    private void LateUpdate()
    {
        if (_writer == null) return;
        _late = Stopwatch.GetTimestamp();
        _lateThread = ThreadSample.Read();
    }

    [HideFromIl2Cpp]
    private void Scan(PatchInstrumentation session)
    {
        var plugins = new HashSet<Assembly>();
        foreach (var plugin in IL2CPPChainloader.Instance.Plugins.Values)
            if (plugin.Instance != null && plugin.Instance is not Plugin)
                plugins.Add(plugin.Instance.GetType().Assembly);

        if (_measurePatches) session.ScanRegistered(plugins);
        int patchCount = session.Count;
        if (_measureManaged) session.ScanManaged(plugins, typeof(MonoBehaviour), _methodTargets);
        int managedCount = session.Count - patchCount;
        if (_measureEft) AttachEftTargets(session);
        _log.LogInfo($"Installed probes for {patchCount} Harmony callbacks, {managedCount} managed methods " +
            $"and {session.Count - patchCount - managedCount} EFT methods. " +
            $"Tracking {session.TargetCount} managed methods in the methods CSV.");
    }

    [HideFromIl2Cpp]
    private static void AttachEftTargets(PatchInstrumentation session)
    {
        session.AttachEft(typeof(GameWorldUnityTickListener), nameof(GameWorldUnityTickListener.Update));
        session.AttachEft(typeof(GameWorldUnityTickListener), nameof(GameWorldUnityTickListener.FixedUpdate));
        session.AttachEft(typeof(GameWorldUnityTickListener), nameof(GameWorldUnityTickListener.LateUpdate));
        session.AttachEft(typeof(GameWorld), nameof(GameWorld.Update));
        session.AttachEft(typeof(GameWorld), nameof(GameWorld.DoWorldTick), typeof(float));
        session.AttachEft(typeof(BotsController), nameof(BotsController.UpdateByUnity));
        session.AttachEft(typeof(BotsList), nameof(BotsList.UpdateByUnity));
        session.AttachEft(typeof(BotOwner), nameof(BotOwner.UpdateManual));
        session.AttachEft(typeof(BotMover), nameof(BotMover.ManualUpdate));
        session.AttachEft(typeof(BotMover), nameof(BotMover.CalcPath), typeof(Vector3));
        session.AttachEft(typeof(BotPathFinderCorePoints), nameof(BotPathFinderCorePoints.GoToPosition),
            typeof(Vector3), typeof(bool), typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool));
    }

    // LocalGame and Fika's CoopGame share this base. HideoutGame uses a different player owner.
    private static bool InRaid(out bool loading)
    {
        loading = false;
        var game = Singleton<AbstractGame>.Instance;
        if (game == null) return false;
        var status = game.Status;
        if (status is not (GameStatus.Running or GameStatus.Runned or GameStatus.Starting or GameStatus.Started) ||
            game.TryCast<BaseLocalGame<EftGamePlayerOwner>>() == null) return false;
        loading = status != GameStatus.Started;
        return !loading;
    }

    private void Update()
    {
        if (_writer == null) return;
        if (_writer.Error != null)
        {
            Stop();
            return;
        }
        if (_retention is { Failed: true })
        {
            _retention.Stop(false);
            _retention = null;
        }

        // Wait until the first Update so other plugins have registered their startup patches.
        if (_scanPatches && _patches != null)
        {
            _scanPatches = false;
            try { Scan(_patches); }
            catch (Exception error)
            {
                _log.LogWarning($"Patch scan incomplete ({error.GetType().Name}). Continuing frame capture.");
            }
        }
        long now = Stopwatch.GetTimestamp();
        bool inRaid = InRaid(out bool loading);
        _retention?.Update(now, inRaid, loading);
        var counters = Counters.Read(_collections(), _used(), _mode(), inRaid);
        PatchSummary managed = default, eft = default;
        var summary = _patches?.Meter.FinishFrame(out managed, out eft) ?? default;
        var disabled = new PatchSummary(-1, 0, 0, default, default);
        _writer.Record(Time.frameCount, now, _late, _fixedTicks, _focused, counters,
            _measurePatches ? summary : disabled, _lateThread,
            _measureManaged ? managed : disabled, _measureEft ? eft : disabled);
        _fixedTicks = 0;
        _late = 0;
        _lateThread = default;
    }

    private void OnApplicationQuit() => Stop(quitting: true);
    private void OnDestroy() => Stop();

    private void Stop(bool quitting = false)
    {
        var writer = _writer;
        _writer = null;
        if (writer == null) return;
        _retention?.Stop(quitting);
        _retention = null;
        _patches?.Stop(quitting);
        _patches = null;
        if (!writer.Stop()) _log.LogWarning("Timed out flushing the recording.");
        if (writer.Error is Exception error)
            _log.LogError($"Recording stopped after a write failure ({error.GetType().Name}).");
        if (writer.Dropped > 0) _log.LogWarning($"Skipped {writer.Dropped} frames while the buffer was full.");
        if (writer.DroppedCalls > 0) _log.LogWarning($"Skipped {writer.DroppedCalls} callback details while the buffer was full.");
        if (writer.DroppedMethods > 0) _log.LogWarning($"Skipped {writer.DroppedMethods} method totals while the buffer was full.");
    }
}
