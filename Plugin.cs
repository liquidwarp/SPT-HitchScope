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
        var minUs = Config.Bind("Recording", "DetailMinMicroseconds", 500,
            new ConfigDescription("Log calls lasting at least this many microseconds. Restart to apply.",
                new AcceptableValueRange<int>(1, int.MaxValue)));
        var minBytes = Config.Bind("Recording", "DetailMinBytes", 4096,
            new ConfigDescription("Also log calls allocating at least this many .NET bytes. Restart to apply.",
                new AcceptableValueRange<int>(1, int.MaxValue)));
        var frames = Path.Combine(directory, "frames-" + stamp);
        var calls = patches.Value ? Path.Combine(directory, "callbacks-" + stamp) : null;
        AddComponent<FrameRecorder>().StartRecording(frames, calls, Log, minUs.Value, minBytes.Value);
        Log.LogInfo($"Recording BepInEx/HitchScope/frames-{stamp}");
    }
}

public sealed class FrameRecorder(IntPtr pointer) : MonoBehaviour(pointer)
{
    private CsvWriter? _writer;
    private bool _scanPatches;
    private PatchInstrumentation? _patches;
    private ManualLogSource _log = null!;
    private long _late;
    private int _fixedTicks;
    private bool _focused;
    private Func<int> _collections = null!, _mode = null!;
    private Func<long> _used = null!;

    [HideFromIl2Cpp]
    internal void StartRecording(string path, string? calls, ManualLogSource log, int minUs, int minBytes)
    {
        _log = log;
        _focused = Application.isFocused;
        _collections = Probe("unity_collections", () => Il2CppSystem.GC.CollectionCount(0), -1);
        _used = Probe("unity_used_bytes", () => Profiler.GetMonoUsedSizeLong(), -1L);
        _mode = Probe("unity_gc_mode", () => (int)GarbageCollector.GCMode, -1);
        _writer = new CsvWriter(path, calls, minUs, minBytes);
        if (calls != null)
        {
            _patches = PatchInstrumentation.Start(message => _log.LogWarning(message), _writer);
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
    private void LateUpdate() => _late = Stopwatch.GetTimestamp();

    // LocalGame and Fika's CoopGame share this base. HideoutGame uses a different player owner.
    private static bool InRaid()
    {
        var game = Singleton<AbstractGame>.Instance;
        return game != null && game.Status == GameStatus.Started &&
            game.TryCast<BaseLocalGame<EftGamePlayerOwner>>() != null;
    }

    private void Update()
    {
        if (_writer == null) return;
        if (_writer.Error != null)
        {
            Stop();
            return;
        }

        // Wait until the first Update so other plugins have registered their startup patches.
        if (_scanPatches && _patches != null)
        {
            _scanPatches = false;
            try
            {
                var plugins = new HashSet<Assembly>();
                foreach (var plugin in IL2CPPChainloader.Instance.Plugins.Values)
                    if (plugin.Instance != null) plugins.Add(plugin.Instance.GetType().Assembly);
                _patches.ScanRegistered(plugins);
                _log.LogInfo($"Installed probes for {_patches.Count} Harmony callbacks.");
            }
            catch (Exception error)
            {
                _log.LogWarning($"Patch scan incomplete ({error.GetType().Name}). Continuing frame capture.");
            }
        }
        long now = Stopwatch.GetTimestamp();
        var counters = Counters.Read(_collections(), _used(), _mode(), InRaid());
        var summary = _patches?.Meter.FinishFrame() ?? new PatchSummary(-1, 0, 0, default, default);
        _writer.Record(Time.frameCount, now, _late, _fixedTicks, _focused, counters, summary);
        _fixedTicks = 0;
        _late = 0;
    }

    private void OnApplicationQuit() => Stop(quitting: true);
    private void OnDestroy() => Stop();

    private void Stop(bool quitting = false)
    {
        var writer = _writer;
        _writer = null;
        if (writer == null) return;
        _patches?.Stop(quitting);
        _patches = null;
        if (!writer.Stop()) _log.LogWarning("Timed out flushing the recording.");
        if (writer.Error is Exception error)
            _log.LogError($"Recording stopped after a write failure ({error.GetType().Name}).");
        if (writer.Dropped > 0) _log.LogWarning($"Skipped {writer.Dropped} frames while the buffer was full.");
        if (writer.DroppedCalls > 0) _log.LogWarning($"Skipped {writer.DroppedCalls} callback details while the buffer was full.");
    }
}
