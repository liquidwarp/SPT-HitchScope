using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using EFT;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.Runtime;
using SPTushonka.Reflection.Patching;

namespace Liquidwarp.HitchScope;

// Keep all version-specific interop access here. No native calls on the scanning thread.
internal sealed class RetentionProbe
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
    private static volatile RetentionProbe? _current;
    private readonly RetentionRecorder _recorder;
    private readonly Action<string> _warn;
    private readonly List<ModulePatch> _hooks = new();
    private readonly List<nint>? _roots;
    private volatile bool _menu;
    internal bool Failed => _recorder.Error != null;

    internal RetentionProbe(string path, Action<string> warn)
    {
        _warn = warn;
        var pool = typeof(Il2CppObjectPool);
        var cache = pool.GetField("s_cache", PrivateStatic)?.GetValue(null)
            as ConcurrentDictionary<nint, WeakReference<Il2CppObjectBase>>;
        var displaced = pool.GetField("s_displaced", PrivateStatic)?.GetValue(null)
            as ConcurrentDictionary<WeakReference<Il2CppObjectBase>, nint>;
        if (cache == null) warn("Interop cache unavailable. Skipping wrapper counts.");
        else if (displaced == null) warn("Interop displaced wrappers unavailable. Counting primary entries only.");
        var injected = typeof(ClassInjector).GetMethod("IsManagedTypeInjected", PrivateStatic, [typeof(Type)])
            ?.CreateDelegate<Func<Type, bool>>();
        if (injected == null) warn("Injected-type identification unavailable.");

        IEnumerable<object> Live()
        {
            // Enumerate directly. Values and ToArray take every lock and copy the pool.
            foreach (var pair in cache!)
                if (pair.Value.TryGetTarget(out var wrapper)) yield return wrapper;
            if (displaced == null) yield break;
            foreach (var pair in displaced)
                if (pair.Key.TryGetTarget(out var wrapper)) yield return wrapper;
        }

        var roots = pool.Assembly.GetType("Il2CppInterop.Runtime.Injection.ManagedReferenceRoots");
        _roots = roots?.GetField("s_Live", PrivateStatic)?.GetValue(null) as List<nint>;
        var reference = pool.Assembly.GetType("Il2CppInterop.Runtime.DelegateSupport+Il2CppToMonoDelegateReference");
        _recorder = new RetentionRecorder(path, cache == null ? null : Live, injected, reference);
        _current = this;
        Attach(new MenuProbe());
        var prepare = roots?.GetMethod("GatherRoot", PrivateStatic, Type.EmptyTypes)
                      ?? roots?.GetMethod("PrepareRoot", PrivateStatic, Type.EmptyTypes);
        if (prepare?.ReturnType == typeof(void))
            Attach(new RootProbe(prepare));
        else warn("Root preparation unavailable. Asset-unload timings disabled.");
        if (_roots == null) warn("Asset-unload root count unavailable.");

        // Older versions keep callbacks on the wrappers. Only native-owned
        // callbacks need handle hooks, and both ends of their lifetime must be observed.
        if (!_recorder.DelegatesOnWrappers && (!Attach(new ReleaseProbe()) || !Attach(new AssignmentProbe())))
            warn("Converted delegate counts unavailable.");
    }

    private bool Attach(ModulePatch patch)
    {
        try
        {
            patch.Enable();
            _hooks.Add(patch);
            return true;
        }
        catch (Exception error)
        {
            _warn($"Retention {patch.GetType().Name} unavailable ({error.GetType().Name}).");
            if (patch.TargetMethod != null) Disable(patch);
            return false;
        }
    }

    internal void Update(long now, bool inRaid, bool loading)
    {
        bool menu = _menu;
        if (menu) _menu = false;
        _recorder.Update(now, inRaid, loading, menu);
    }

    internal void Stop(bool quitting)
    {
        _current = null;
        if (!quitting)
            foreach (var patch in _hooks) Disable(patch);
        if (!_recorder.Stop()) _warn("Timed out stopping retention recording.");
        if (_recorder.Dropped != 0) _warn($"Skipped {_recorder.Dropped} retention events.");
        if (_recorder.Error is { } error) _warn($"Retention recording failed ({error.GetType().Name}).");
    }

    private void Disable(ModulePatch patch)
    {
        try { patch.Disable(); }
        catch (Exception error) { _warn($"Could not remove {patch.GetType().Name} ({error.GetType().Name})."); }
    }

    private sealed class MenuProbe() : ModulePatch(MyModInfo.MOD_GUID)
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(MainMenuShowOperation).GetMethod(nameof(MainMenuShowOperation.ActivatePreparedProfile), Type.EmptyTypes)!;

        [PatchPostfix]
        private static void Activated()
        {
            if (_current is { } session) session._menu = true;
        }
    }

    // The native target owns the managed delegate. Its temporary wrapper can
    // disappear while the callback is still subscribed. Never retain the target.
    private sealed class AssignmentProbe() : ModulePatch(MyModInfo.MOD_GUID)
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(ClassInjector).GetMethod(nameof(ClassInjector.AssignGcHandle), [typeof(nint), typeof(GCHandle)])!;

        [PatchPostfix]
        private static void Assigned(nint pointer, GCHandle gcHandle)
        {
            if (_current is { } session && gcHandle.IsAllocated && gcHandle.Target is Delegate callback)
                session._recorder.Delegates[pointer] = callback.Method;
        }
    }

    private sealed class ReleaseProbe() : ModulePatch(MyModInfo.MOD_GUID)
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(ClassInjector).GetMethod("Finalize", [typeof(nint)])!;

        [PatchPrefix]
        private static void Releasing(nint ptr) => _current?._recorder.Delegates.TryRemove(ptr, out _);
    }

    // Root preparation runs before IL2CPP stops the world. Never walk the
    // pool, format messages, write files or call Unity in its hooks.
    private sealed class RootProbe(MethodInfo target) : ModulePatch(MyModInfo.MOD_GUID)
    {
        protected override MethodBase GetTargetMethod() => target;

        [PatchPrefix]
        private static void Begin(out long __state) => __state = Stopwatch.GetTimestamp();

        [PatchPostfix]
        private static void End(long __state)
        {
            long end = Stopwatch.GetTimestamp();
            if (_current is { } session)
                session._recorder.AssetUnload(end, session._roots?.Count ?? -1, end - __state);
        }
    }
}
