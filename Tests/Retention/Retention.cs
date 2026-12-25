#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.Runtime;

// Compiled only into disposable client tests. All calls run on Unity's main thread.
internal static class Retention
{
    private static Assembly? _plugin;
    private static Action<string> _write = Console.WriteLine;
    private static readonly List<(string Type, Il2CppSystem.WeakReference Owner)> Owners = new();
    private static readonly List<(string Type, WeakReference<Il2CppObjectBase> Wrapper)> Wrappers = new();
    private static int _runs;

    internal static void Initialize(Assembly plugin, Action<string>? write = null)
    {
        _plugin = plugin;
        _write = write ?? Console.WriteLine;
    }

    internal static int Runs => _runs;

    internal static T Bare<T>() where T : Il2CppObjectBase =>
        Il2CppObjectPool.Get<T>(IL2CPP.il2cpp_object_new(Il2CppClassPointerStore<T>.NativeClassPtr));

    internal static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    // A managed wrapper can die while the native owner is still alive.
    internal static void TrackOwner(Il2CppSystem.Object owner) =>
        Owners.Add((owner.GetType().Name, new Il2CppSystem.WeakReference(owner)));

    // For Unity-controlled native lifetimes, test whether the mod still holds
    // the original managed wrapper, independently of native object destruction.
    internal static void TrackWrapper(Il2CppObjectBase wrapper) =>
        Wrappers.Add((wrapper.GetType().Name, new WeakReference<Il2CppObjectBase>(wrapper)));

    internal static void AssertGrowth(string name, Action operation, int delegatesPerOperation = 0,
        int iterations = 25, int batches = 3, int enumeratorsPerOperation = 0, int componentsPerOperation = 0)
    {
        var plugin = _plugin ?? throw new InvalidOperationException("Initialize Retention with the client plugin assembly.");
        Check(iterations > 0 && batches >= 2, "Use at least two nonempty batches.");
        try
        {
            Exercise(operation, 1);
            var baseline = Measure(plugin, name);
            for (int batch = 1; batch <= batches; batch++)
            {
                Exercise(operation, iterations);
                var current = Measure(plugin, name);
                int n = checked(batch * iterations);
                var growth = new Counts(current.Delegates - baseline.Delegates,
                    current.Enumerators - baseline.Enumerators, current.Components - baseline.Components);
                var limit = new Counts(checked(n * delegatesPerOperation),
                    checked(n * enumeratorsPerOperation), checked(n * componentsPerOperation));
                Check(growth.Delegates <= limit.Delegates && growth.Enumerators <= limit.Enumerators &&
                    growth.Components <= limit.Components, $"{name} after {n} operations grew by {growth}, allowed {limit}.");
                _write($"{name} after {n} operations grew by {growth}. Managed heap {GC.GetTotalMemory(false)} bytes.");
            }
            _runs++;
        }
        finally
        {
            Owners.Clear();
            Wrappers.Clear();
        }
    }

    // Finish the fixture's stack frame before collecting. Never hold strong
    // references to the objects under test in the caller or the measurement.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Exercise(Action operation, int iterations)
    {
        for (int i = 0; i < iterations; i++) operation();
    }

    private readonly record struct Counts(int Delegates, int Enumerators, int Components);

    private static Counts Measure(Assembly plugin, string name)
    {
        for (int pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            IL2CPP.il2cpp_gc_collect(2);
        }
        foreach (var (type, owner) in Owners)
            Check(!owner.IsAlive, $"{name} retained a native {type}.");
        foreach (var (type, wrapper) in Wrappers)
            Check(!wrapper.TryGetTarget(out _), $"{name} retained a managed {type} wrapper.");
        Owners.Clear();
        Wrappers.Clear();
        return Snapshot(plugin);
    }

    private static T Field<T>(string name) where T : class =>
        typeof(Il2CppObjectPool).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as T
        ?? throw new InvalidOperationException($"Incompatible Il2CppObjectPool.{name}. Check the installed interop version.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Counts Snapshot(Assembly plugin)
    {
        var pool = Field<ConcurrentDictionary<nint, WeakReference<Il2CppObjectBase>>>("s_cache");
        var displaced = Field<ConcurrentDictionary<WeakReference<Il2CppObjectBase>, nint>>("s_displaced");
        Check(!pool.IsEmpty, "Interop object pooling is inactive.");
        int delegates = 0, enumerators = 0, components = 0;
        void Count(WeakReference<Il2CppObjectBase> entry)
        {
            if (!entry.TryGetTarget(out var wrapper)) return;
            var type = wrapper.GetType();
            if (type.Name == "Il2CppToMonoDelegateReference")
            {
                var handler = type.GetField("ReferencedDelegate")?.GetValue(wrapper) as Delegate
                    ?? throw new InvalidOperationException("Cannot attribute an interop delegate.");
                if (handler.Method.Module.Assembly == plugin) delegates++;
            }
            // The isolated client runs no other test scenarios concurrently.
            if (wrapper is ManagedEnumerator) enumerators++;
            if (type.Assembly == plugin) components++;
        }
        foreach (var pair in pool) Count(pair.Value);
        foreach (var pair in displaced) Count(pair.Key);
        return new Counts(delegates, enumerators, components);
    }
}
