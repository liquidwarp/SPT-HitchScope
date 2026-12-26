using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;

namespace Liquidwarp.HitchScope;

internal sealed class RetentionRecorder
{
    private readonly record struct Request(long Timestamp, int Raid, string Phase, long Duration = 0, int Roots = -1);
    private readonly BlockingCollection<Request> _pending = new(64);
    private readonly Thread _worker;
    private readonly Func<IEnumerable<object>>? _live;
    private readonly Func<Type, bool>? _injected;
    private readonly Type? _delegateReference;
    private readonly FieldInfo? _legacyDelegate;
    internal bool DelegatesOnWrappers => _legacyDelegate != null;
    // Assignment and finalization run on different threads. The key is only an identity.
    internal readonly ConcurrentDictionary<nint, MethodInfo> Delegates = new();
    private long _start;
    private int _raid, _dropped;
    private volatile bool _active, _stopping;
    private bool _loading;
    internal volatile Exception? Error;
    internal int Dropped => Volatile.Read(ref _dropped);

    internal RetentionRecorder(string path, Func<IEnumerable<object>>? live, Func<Type, bool>? injected, Type? delegateReference)
    {
        _live = live;
        _injected = injected;
        _delegateReference = delegateReference;
        _legacyDelegate = delegateReference?.GetField("ReferencedDelegate", BindingFlags.Instance | BindingFlags.Public);
        _worker = new Thread(() => Write(path))
        {
            IsBackground = true, Name = "HitchScope retention", Priority = ThreadPriority.BelowNormal
        };
        _worker.Start();
    }

    // The Unity thread publishes only boundaries. Raid numbers count observed starts.
    internal void Update(long now, bool inRaid, bool loading, bool menu)
    {
        bool first = _start == 0;
        if (first) Volatile.Write(ref _start, now);
        bool wasActive = _active;
        if (inRaid && !wasActive) Interlocked.Increment(ref _raid);
        _active = inRaid;
        if (inRaid)
        {
            if (!wasActive) Enqueue(new(now, _raid, "raid_start"));
        }
        else if (_live != null)
        {
            string? phase = menu ? "menu" : wasActive ? "raid_end" : loading && !_loading ? "loading" : first ? "startup" : null;
            if (phase != null) Enqueue(new(now, _raid, phase));
        }
        _loading = loading;
    }

    internal void AssetUnload(long end, int roots, long duration)
    {
        if (Volatile.Read(ref _start) != 0)
            Enqueue(new(end, Volatile.Read(ref _raid), "asset_unload", duration, roots));
    }

    private void Enqueue(Request request)
    {
        if (_stopping || Error != null) return;
        try
        {
            if (!_pending.TryAdd(request)) Interlocked.Increment(ref _dropped);
        }
        catch (InvalidOperationException) { /* Recording stopped during an unload. */ }
    }

    internal bool Stop()
    {
        _stopping = true;
        _pending.CompleteAdding();
        return _worker.Join(1500);
    }

    private bool Cancelled(int raid) => _stopping || _active || Volatile.Read(ref _raid) != raid;

    private void Write(string path)
    {
        try
        {
            using var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            file.WriteLine("elapsed_ms,raid,phase,kind,assembly,name,count,delta,scan_ms,root_count,prepare_ms");
            file.Flush();
            var previous = new Dictionary<Group, int>();
            foreach (var request in _pending.GetConsumingEnumerable())
            {
                string prefix = FormattableString.Invariant(
                    $"{Stopwatch.GetElapsedTime(_start, request.Timestamp).TotalMilliseconds:F3},{request.Raid},{request.Phase},");
                if (request.Phase == "asset_unload")
                {
                    double ms = request.Duration * 1000.0 / Stopwatch.Frequency;
                    file.WriteLine(prefix + FormattableString.Invariant($"roots,,,,,,{request.Roots},{ms:F3}"));
                }
                else if (request.Phase == "raid_start")
                    file.WriteLine(prefix + "boundary,,,,,,,");
                else
                {
                    long start = Stopwatch.GetTimestamp();
                    var counts = Scan(request.Raid);
                    if (counts == null)
                        file.WriteLine(prefix + "cancelled,,,,,,,");
                    else
                    {
                        string scan = Stopwatch.GetElapsedTime(start).TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture);
                        foreach (var (group, count) in counts)
                            Row(file, prefix, group, count, previous.Count == 0 ? null : count - previous.GetValueOrDefault(group), scan);
                        foreach (var (group, count) in previous)
                            if (!counts.ContainsKey(group)) Row(file, prefix, group, 0, -count, scan);
                        previous = counts;
                    }
                }
                file.Flush();
            }
        }
        catch (Exception error) { Error = error; }
    }

    private readonly record struct Group(string Kind, string Assembly, string Name);

    private static void Row(StreamWriter file, string prefix, Group group, int count, int? delta, string scan)
    {
        static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        file.WriteLine(prefix + FormattableString.Invariant(
            $"{group.Kind},{Quote(group.Assembly)},{Quote(group.Name)},{count},{delta},{scan},,"));
    }

    // Only strings and counts survive in the previous snapshot.
    private Dictionary<Group, int>? Scan(int raid)
    {
        if (Cancelled(raid)) return null;
        var types = new Dictionary<Type, int>();
        var methods = new Dictionary<MethodInfo, int>();
        var iterators = new Dictionary<Type, int>();
        var fields = new Dictionary<Type, FieldInfo?>();
        int total = 0;
        foreach (var wrapper in _live!())
        {
            if (Cancelled(raid)) return null;
            total++;
            var type = wrapper.GetType();
            types[type] = types.GetValueOrDefault(type) + 1;
            if (!fields.TryGetValue(type, out var field))
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                field = type == _delegateReference ? _legacyDelegate : type.FullName switch
                {
                    "Il2CppInterop.Runtime.ManagedEnumerator" or
                    "BepInEx.Unity.IL2CPP.Utils.Collections.Il2CppManagedEnumerator" => type.GetField("enumerator", flags),
                    _ => null
                };
                fields.Add(type, field);
            }
            var value = field?.GetValue(wrapper);
            if (value is Delegate callback)
            {
                var method = callback.Method;
                methods[method] = methods.GetValueOrDefault(method) + 1;
            }
            else if (value != null)
            {
                var iterator = value.GetType();
                iterators[iterator] = iterators.GetValueOrDefault(iterator) + 1;
            }
        }

        if (!DelegatesOnWrappers)
        {
            foreach (var pair in Delegates)
            {
                if (Cancelled(raid)) return null;
                methods[pair.Value] = methods.GetValueOrDefault(pair.Value) + 1;
            }
        }

        var counts = new Dictionary<Group, int> { [new("total", "", "")] = total };
        void Add(string kind, Assembly assembly, string name, int count)
        {
            var key = new Group(kind, assembly.GetName().Name ?? "", name);
            counts[key] = counts.GetValueOrDefault(key) + count;
        }
        foreach (var (type, count) in types)
        {
            if (Cancelled(raid)) return null;
            var name = type.FullName ?? type.Name;
            Add("wrapper", type.Assembly, name, count);
            if (fields[type] == null && type != _delegateReference && _injected?.Invoke(type) == true)
                Add("injected", type.Assembly, name, count);
        }
        foreach (var (method, count) in methods)
        {
            if (Cancelled(raid)) return null;
            var parameters = Array.ConvertAll(method.GetParameters(), p => p.ParameterType.ToString());
            Add("delegate", method.Module.Assembly,
                $"{method.DeclaringType?.FullName}.{method.Name}({string.Join(", ", parameters)})", count);
        }
        foreach (var (type, count) in iterators)
            Add("iterator", type.Assembly, type.FullName ?? type.Name, count);
        return Cancelled(raid) ? null : counts;
    }
}
