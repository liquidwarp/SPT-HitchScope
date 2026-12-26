using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace Liquidwarp.HitchScope;

internal sealed class PatchInstrumentation(Action<string> warn, CsvWriter writer)
{
    // Optional diagnostics only. Resolve names against loaded plugins at startup.
    internal const string DefaultTargets =
        "BetterBepInEx:BetterBepInEx.MenuHost.OnGUI, " +
        "BetterBepInEx:BetterBepInEx.MenuWindow.DrawWindow, " +
        "BetterBepInEx:BetterBepInEx.MenuWindow.DrawBackdrop, " +
        "BetterBepInEx:BetterBepInEx.MenuWindow.DrawPopup, " +
        "BetterBepInEx:BetterBepInEx.MenuWindow.DrawSidebar, " +
        "BetterBepInEx:BetterBepInEx.MenuWindow.DrawContent, " +
        "BetterBepInEx:BetterBepInEx.MenuWindow.DrawRow, " +
        "BetterBepInEx:BetterBepInEx.Skin.Build, " +
        "Liquidwarp-MunitionsExpert:Liquidwarp.MunitionsExpert.AmmoBackgroundColor.GetItem, " +
        "Liquidwarp-MunitionsExpert:Liquidwarp.MunitionsExpert.AmmoBoxExtensions.GetCartridgeTemplate, " +
        "Liquidwarp-MunitionsExpert:Liquidwarp.MunitionsExpert.AmmoTemplateExtensions.GetPenetrationArmorClass, " +
        "Liquidwarp-MunitionsExpert:Liquidwarp.MunitionsExpert.AmmoBackgroundColor.TryGet, " +
        "Liquidwarp-MunitionsExpert:Liquidwarp.MunitionsExpert.AmmoBackgroundColor.ApplyColor, " +
        "Liquidwarp-MunitionsExpert:Liquidwarp.MunitionsExpert.AmmoBackgroundColor.Apply";

    private const BindingFlags StaticMethods = BindingFlags.Static | BindingFlags.DeclaredOnly |
        BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceMethods = BindingFlags.Instance | BindingFlags.DeclaredOnly |
        BindingFlags.Public | BindingFlags.NonPublic;

    // Registration and measurement are confined to the Unity thread.
    [ThreadStatic] private static PatchInstrumentation? _current;
    private RegistrationProbe? _registration;
    private readonly Dictionary<MethodInfo, ModulePatch> _probes = new();
    private readonly HashSet<Type> _slots = new();
    private readonly Dictionary<(Assembly, CallKind), PatchMeter.Mod> _mods = new();
    internal readonly PatchMeter Meter = new(writer);
    internal int Count => _probes.Count;
    internal int TargetCount { get; private set; }

    internal static PatchInstrumentation Start(Action<string> warn, CsvWriter writer, bool patches = true)
    {
        var session = new PatchInstrumentation(warn, writer);
        if (patches)
        {
            session._registration = new RegistrationProbe();
            try { session._registration.Enable(); }
            catch (Exception error) { warn($"Early patch discovery unavailable ({error.GetType().Name})."); }
        }
        _current = session;
        return session;
    }

    internal void Stop(bool quitting)
    {
        if (_current != this) return;
        _current = null;
        if (quitting) return;

        // A failed recording can leave hours of gameplay ahead. Remove only our own probes.
        if (_registration != null) Disable(_registration);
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
                    if (IsPatchCallback(method)) session.Attach(method);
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

    internal void ScanManaged(HashSet<Assembly> plugins, Type behaviour, string targets = "")
    {
        // Resolve first so a selected Unity message gets one probe with totals.
        foreach (var target in targets.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            AttachTarget(plugins, target);

        foreach (var assembly in plugins)
        {
            Type?[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException error)
            {
                types = error.Types;
                warn($"Partial type discovery in {assembly.GetName().Name}.");
            }
            catch (Exception error) { ReportSkipped(assembly.GetName().Name!, error); continue; }

            foreach (var type in types)
            {
                if (type == null || !type.IsClass || type.IsGenericType) continue;
                try
                {
                    bool component = behaviour.IsAssignableFrom(type);
                    // C# coroutine state machines implement IEnumerator. Exclude
                    // IEnumerable iterators used by ordinary collection traversal.
                    if (!component && !(type.IsDefined(typeof(CompilerGeneratedAttribute)) &&
                        typeof(IEnumerator).IsAssignableFrom(type) && !typeof(IEnumerable).IsAssignableFrom(type))) continue;
                    foreach (var method in type.GetMethods(InstanceMethods))
                    {
                        if (component ? method.Name is not ("Update" or "LateUpdate" or "FixedUpdate" or "OnGUI")
                                      : method.Name != "MoveNext") continue;
                        if (method.ReturnType == (component ? typeof(void) : typeof(bool)) &&
                            method.GetParameters().Length == 0) Attach(method, CallKind.Managed);
                    }
                }
                catch (Exception error) { ReportSkipped(type.FullName!, error); }
            }
        }
    }

    private static bool IsPatchCallback(MethodInfo method) =>
        method.IsDefined(typeof(PatchPrefixAttribute)) || method.IsDefined(typeof(PatchPostfixAttribute)) ||
        method.IsDefined(typeof(PatchFinalizerAttribute));

    private void AttachTarget(HashSet<Assembly> plugins, string target)
    {
        int colon = target.IndexOf(':');
        int dot = target.LastIndexOf('.');
        if (colon <= 0 || dot <= colon + 1 || dot == target.Length - 1)
        {
            warn("Invalid ManagedMethodTargets entry. Expected Assembly:Namespace.Type.Method.");
            return;
        }

        string assemblyName = target[..colon];
        foreach (var assembly in plugins)
        {
            if (assembly.GetName().Name != assemblyName) continue;
            try
            {
                var type = assembly.GetType(target[(colon + 1)..dot]);
                var method = type?.GetMethod(target[(dot + 1)..], InstanceMethods | StaticMethods);
                if (type == null || method == null || method.Module.Assembly != assembly || type.IsGenericType ||
                    method.IsGenericMethod || method.IsAbstract || method.GetMethodBody() == null)
                {
                    warn($"Skipped {target} (no eligible managed method).");
                    return;
                }
                if (method.IsStatic && IsPatchCallback(method))
                {
                    warn($"Skipped {target} (SPT callback belongs to MeasureHarmonyPatches).");
                    return;
                }
                Attach(method, CallKind.Managed, track: true);
            }
            catch (Exception error) { ReportSkipped(target, error); }
            return;
        }
    }

    internal void AttachEft(Type type, string name, params Type[] parameters)
    {
        try
        {
            var target = type.GetMethod(name, InstanceMethods, null, parameters, null);
            if (target == null) throw new MissingMethodException();
            Attach(target, CallKind.Eft);
        }
        catch (Exception error) { ReportSkipped($"{type.FullName}.{name}", error); }
    }

    private void ReportSkipped(string name, Exception error) =>
        warn($"Skipped {name} ({error.GetType().Name}).");

    private void Attach(MethodInfo method, CallKind kind = CallKind.Patch, bool track = false)
    {
        // Only explicitly selected managed helpers can be either static or instance methods.
        if (!track && method.IsStatic != (kind == CallKind.Patch)) return;
        if (method.DeclaringType is not Type type || type == typeof(RegistrationProbe) ||
            method.IsGenericMethod || type.IsGenericType || method.IsAbstract || _probes.ContainsKey(method)) return;
        ModulePatch? probe = null;
        try
        {
            if (method.GetMethodBody() == null) return;
            var assembly = method.Module.Assembly;
            if (!_mods.TryGetValue((assembly, kind), out var mod))
                _mods.Add((assembly, kind), mod = new PatchMeter.Mod(assembly.GetName().Name!, kind));

            var callback = new PatchMeter.Callback(mod, CallbackName(type, method), track);
            probe = CreateProbe(type, method, callback);
            Meter.Reserve(kind, Count + 1);
            probe.Enable();
            _probes.Add(method, probe);
            if (track) TargetCount++;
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
        foreach (var other in type.GetMethods(method.IsStatic ? StaticMethods : InstanceMethods))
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
            session.Meter.Begin(_callback, entry, out __state);
        }

        [PatchFinalizer]
        private static void End(in PatchMeter.Sample __state)
        {
            long end = Stopwatch.GetTimestamp();
            if (__state.Start != 0) _current?.Meter.End(_callback, __state, end);
        }
    }
}
