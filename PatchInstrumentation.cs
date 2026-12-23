using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace Liquidwarp.HitchScope;

internal sealed class PatchInstrumentation(Action<string> warn, CsvWriter writer)
{
    private const BindingFlags StaticMethods = BindingFlags.Static | BindingFlags.DeclaredOnly |
        BindingFlags.Public | BindingFlags.NonPublic;

    // Registration and measurement are confined to the Unity thread.
    [ThreadStatic] private static PatchInstrumentation? _current;
    private readonly RegistrationProbe _registration = new();
    private readonly Dictionary<MethodInfo, ModulePatch> _probes = new();
    private readonly HashSet<Type> _slots = new();
    private readonly Dictionary<Assembly, PatchMeter.Mod> _mods = new();
    internal readonly PatchMeter Meter = new(writer);
    internal int Count => _probes.Count;

    internal static PatchInstrumentation Start(Action<string> warn, CsvWriter writer)
    {
        var session = new PatchInstrumentation(warn, writer);
        try { session._registration.Enable(); }
        catch (Exception error) { warn($"Early patch discovery unavailable ({error.GetType().Name})."); }
        _current = session;
        return session;
    }

    internal void Stop(bool quitting)
    {
        if (_current != this) return;
        _current = null;
        if (quitting) return;

        // A failed recording can leave hours of gameplay ahead. Remove only our own probes.
        Disable(_registration);
        foreach (var probe in _probes.Values) Disable(probe);
        _probes.Clear();
    }

    private void Disable(ModulePatch probe)
    {
        try { probe.Disable(); }
        catch (Exception error) { warn($"Could not remove {probe.TargetMethod?.Name} probe ({error.GetType().Name})."); }
    }

    // Attach before Harmony compiles a wrapper that might inline the callback.
    private sealed class RegistrationProbe() : ModulePatch(MyModInfo.MOD_GUID)
    {
        protected override MethodBase GetTargetMethod() => typeof(ModulePatch).GetMethod(nameof(Enable), Type.EmptyTypes)!;

        [PatchPrefix]
        private static void BeforeEnable(ModulePatch __instance)
        {
            var session = _current;
            if (session == null || __instance is RegistrationProbe) return;
            var type = __instance.GetType();
            if (type.IsGenericType) return;
            try
            {
                foreach (var method in type.GetMethods(StaticMethods))
                    if (method.IsDefined(typeof(PatchPrefixAttribute)) || method.IsDefined(typeof(PatchPostfixAttribute)) ||
                        method.IsDefined(typeof(PatchFinalizerAttribute))) session.Attach(method);
            }
            catch (Exception error) { session.ReportSkipped(type.Name, error); }
        }
    }

    // Take a snapshot before adding probes, since attachment changes Harmony's registry.
    internal void ScanRegistered(HashSet<Assembly> plugins)
    {
        var candidates = new HashSet<MethodInfo>();
        foreach (var target in Harmony.GetAllPatchedMethods())
        {
            var info = Harmony.GetPatchInfo(target);
            if (info == null) continue;
            Collect(info.Prefixes);
            Collect(info.Postfixes);
            Collect(info.Finalizers);
        }
        foreach (var method in candidates) Attach(method);

        void Collect(IEnumerable<Patch> patches)
        {
            foreach (var patch in patches)
            {
                var method = patch.PatchMethod;
                if (method?.DeclaringType is Type type && plugins.Contains(type.Assembly))
                    candidates.Add(method);
            }
        }
    }

    private void ReportSkipped(string name, Exception error) =>
        warn($"Skipped {name} ({error.GetType().Name}).");

    private void Attach(MethodInfo method)
    {
        if (method.DeclaringType is not Type type || type == typeof(RegistrationProbe) ||
            !method.IsStatic || method.IsGenericMethod || type.IsGenericType ||
            method.IsAbstract || _probes.ContainsKey(method)) return;
        ModulePatch? probe = null;
        try
        {
            if (method.GetMethodBody() == null) return;
            var assembly = method.Module.Assembly;
            if (!_mods.TryGetValue(assembly, out var mod))
                _mods.Add(assembly, mod = new PatchMeter.Mod(assembly.GetName().Name!));

            var callback = new PatchMeter.Callback(mod, CallbackName(type, method));
            probe = CreateProbe(type, method, callback);
            Meter.Reserve(Count + 1);
            probe.Enable();
            _probes.Add(method, probe);
        }
        catch (Exception error)
        {
            // SPT installs prefix and finalizer separately. Undo a partial registration.
            if (probe?.TargetMethod != null) Disable(probe);
            ReportSkipped($"{type.FullName}.{method.Name}", error);
        }
    }

    private static string CallbackName(Type type, MethodInfo method)
    {
        string name = $"{type.FullName}.{method.Name}";
        foreach (var other in type.GetMethods(StaticMethods))
        {
            if (other == method || other.Name != method.Name) continue;
            var types = Array.ConvertAll(method.GetParameters(), p => p.ParameterType.ToString());
            return $"{name}({string.Join(", ", types)})";
        }
        return name;
    }

    // A closed generic gives each callback its own static identity. For multiple
    // callbacks on one type, use T, Next<T>, Next<Next<T>>, etc. This avoids the
    // 96-byte per-call allocation observed with Harmony's __originalMethod lookup.
    private sealed class Next<T>;

    private ModulePatch CreateProbe(Type slot, MethodInfo method, PatchMeter.Callback callback)
    {
        while (!_slots.Add(slot)) slot = typeof(Next<>).MakeGenericType(slot);
        var probeType = typeof(CallbackProbe<>).MakeGenericType(slot);
        return (ModulePatch)Activator.CreateInstance(probeType, method, callback)!;
    }

    private sealed class CallbackProbe<T> : ModulePatch
    {
        private static PatchMeter.Callback _callback = null!;
        private readonly MethodInfo _target;

        public CallbackProbe(MethodInfo target, PatchMeter.Callback callback) : base(MyModInfo.MOD_GUID)
        {
            _target = target;
            _callback = callback;
        }

        protected override MethodBase GetTargetMethod() => _target;

        [PatchPrefix]
        private static void Begin(out PatchMeter.Sample __state)
        {
            long entry = Stopwatch.GetTimestamp();
            var session = _current;
            if (session == null)
            {
                __state = default;
                return;
            }
            session.Meter.Begin(entry, out __state);
        }

        [PatchFinalizer]
        private static void End(in PatchMeter.Sample __state)
        {
            long end = Stopwatch.GetTimestamp();
            if (__state.Start != 0) _current?.Meter.End(_callback, __state, end);
        }
    }
}
