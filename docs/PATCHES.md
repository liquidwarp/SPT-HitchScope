# Harmony patch inventory

HitchScope targets SPT 5.0 (EFT 48982). The four probe settings under `Recording` are independent and default to enabled. Restart the client after changes. Disabling all four leaves frame, thread and memory counters running without method probes or a callback file.

| Setting | Detail kind | Coverage |
| --- | --- | --- |
| `MeasureHarmonyPatches` | `patch` | Eligible Harmony callbacks discovered during registration and startup |
| `MeasureManagedUpdates` | `managed` | Plugin MonoBehaviour messages, managed coroutine steps and explicitly selected helpers |
| `MeasureEftUpdates` | `eft` | Selected world, AI, movement and pathfinding calls |
| `MeasureInteropRetention` | Separate retention CSV | Wrapper snapshots, converted delegate targets and asset-unload root preparation |

## Retention targets

[RetentionProbe](../RetentionProbe.cs) installs four hooks when `MeasureInteropRetention` is enabled, independently of callback timing. It checks root and delegate support separately at startup. Check the log for skipped probes before interpreting [snapshot counts](DESIGN.md#il2cpp-retention).

| Target | Hook | Measurement |
| --- | --- | --- |
| `MainMenuShowOperation.ActivatePreparedProfile()` | Postfix | Request a menu snapshot on the next Update. |
| `ManagedReferenceRoots.GatherRoot()` | Prefix and postfix | Time successful root preparation and read the final `s_Live` count. The hook queues numbers without traversing the pool or forcing a collection. |
| `ClassInjector.Finalize(IntPtr)` | Prefix | Remove the native target's entry before IL2CPP can reuse its address. |
| `ClassInjector.AssignGcHandle(IntPtr, GCHandle)` | Postfix | Record the callback method when the assigned handle holds a managed delegate. Enable this hook only after the finalization hook succeeds. |

## Update targets

With `MeasureManagedUpdates` enabled, `Recording.ManagedMethodTargets` adds per-frame totals for selected instance or static methods. Enter a comma-separated list of `Assembly:Namespace.Type.Method` names using the simple assembly name and exact casing. Clear the setting and restart to disable these additional probes. Only loaded plugin assemblies are searched. Overloaded, generic, inherited, abstract and bodyless targets are skipped. Each selected Unity message still has only one probe. SPT prefix, postfix and finalizer methods remain under `MeasureHarmonyPatches`.

The [default target list](../PatchInstrumentation.cs) covers optional menu and inventory helpers. Missing plugins are ignored silently. If a loaded plugin lacks a selected type or method, HitchScope logs the skipped target and continues with the rest. An existing configuration keeps its saved list. Reset the setting to its default and restart to pick up new targets. The recorder does not capture method arguments, window contents or setting values.

At the first recorder Update, [the scanner](../PatchInstrumentation.cs) examines loaded BepInEx plugin assemblies except HitchScope. It targets declared parameterless instance methods returning void named `Update`, `FixedUpdate`, `LateUpdate` or `OnGUI` on MonoBehaviour subclasses. It also times `MoveNext()` on compiler-generated non-generic IEnumerator classes that do not implement IEnumerable. These are individual synchronous steps, excluding time suspended between yields. The scanner can also see manually advanced iterators. It skips generic types, native coroutine bodies, ordinary enumerable iterators and async task state machines.

[The EFT list](../Plugin.cs) resolves declared instance methods on concrete interop types. Each uses the same SPT prefix and finalizer as managed callbacks. The selected entry points do not cover the entire engine.

| Type | Methods |
| --- | --- |
| `EFT.GameWorldUnityTickListener` | `Update`, `FixedUpdate`, `LateUpdate` |
| `EFT.GameWorld` | `Update`, `DoWorldTick(float)` |
| `EFT.BotsController`, `BotsList` | `UpdateByUnity` |
| `EFT.BotOwner` | `UpdateManual` |
| `BotMover` | `ManualUpdate`, `CalcPath(Vector3)` |
| `BotPathFinderCorePoints` | `GoToPosition(Vector3, bool, float, bool, bool, bool, bool, bool)` |

EFT timings include time inside the detoured wrapper and synchronous descendants except separately measured work in self metrics. Native transitions can add overhead outside the probe counters. Inlined code or virtual overrides can bypass targets. Compare a run with EFT probes off if these costs matter.

## Interpreting selected methods

Check the startup log for the selected method count and skipped targets. In `methods-*.csv`, `duration_ms` includes nested calls. Use `self_ms` and `self_alloc_bytes` to compare stages without counting children twice. Counts cover all callers in a frame. The CSV does not record a call tree.

Measured helper work moves from the enclosing Harmony callback's self time to the managed group. Compare whole frame gaps as well as both groups. Check call counts before interpreting missing rows. Inlining can bypass a probe, and instrumenting a type can shift initialization costs to registration.

## Registration

| Patch | Target | Hook | Feature |
| --- | --- | --- | --- |
| `RegistrationProbe` | `SPTushonka.Reflection.Patching.ModulePatch.Enable()` (public, parameterless) | Prefix `BeforeEnable(ModulePatch __instance)` | Finds static methods declared on the patch class with `PatchPrefix`, `PatchPostfix` or `PatchFinalizer`. Attaches probes before Harmony compiles the target wrapper. [Source](../PatchInstrumentation.cs) |

The plugin GUID `000.net.liquidwarp.hitchscope` favors early loading among independent BepInEx plugins. Early attachment matters because a wrapper can inline a small callback. Registering a probe later cannot recover calls already inlined into that wrapper.

[FrameRecorder.Update](../Plugin.cs) also performs a one-time fallback scan. It gathers the assemblies of loaded BepInEx plugin instances. `ScanRegistered` reads Harmony's prefix, postfix and finalizer lists and collects candidate methods from those assemblies before adding any probes. Taking a snapshot avoids modifying the registry during enumeration. A method seen through both paths receives one probe.

## Callback timing

| Patch | Target | Hook | Feature |
| --- | --- | --- | --- |
| `CallbackProbe<T>` | The managed callback's own `MethodInfo` | Prefix `Begin(out PatchMeter.Sample __state)` | Saves timestamps, allocation baseline and running frame totals on the Unity thread. Worker calls receive an empty sample. [Source](../PatchInstrumentation.cs) |
| `CallbackProbe<T>` | The same callback | Finalizer `End(in PatchMeter.Sample __state)` | Completes a valid sample on return or exception. Preserves the callback's return value and exception. [Accounting](../PatchMeter.cs) |

Both hooks apply to each eligible prefix, postfix or finalizer. A postfix used on several game targets still has one measured method. Calls aggregate under its declaring assembly and callback name. The CSV does not identify which original game target invoked it. Overloaded static methods include parameter types in the recorded name.

Each callback needs a distinct static identity. The first callback on a declaring type uses that type as the generic slot. Additional methods use `Next<T>`, `Next<Next<T>>` and so on. Only the probe class is generic. This avoids the 96 bytes per invocation observed when asking Harmony for `__originalMethod` in the SPT 5.0 offline test.

## Coverage limits

- Harmony discovery accepts static methods. Automatic update discovery and EFT targets accept instance methods. Explicit managed targets accept both. All skip generic methods, generic declaring types, abstract methods, methods without a managed body, the registration probe and previously attached methods. The generated probe classes are generic and therefore excluded from discovery.
- The thread-local session records only calls on its owning thread. It measures the synchronous portion of an async callback. Later continuations, worker tasks, native detours and transpiler-injected instructions have no independent probes.
- The registration prefix continues to observe supported SPT registrations on that thread after the initial scan. Later registrations that bypass this path can be missed. An installed probe count reports successful attachments, with no guarantee that every call site reaches them.
- A call directly to an instrumented method also reaches its probe. The observer cannot distinguish such calls from Harmony dispatch.

## Cleanup and verification

All probe classes derive from SPT's `ModulePatch`. HitchScope retains the instances it enables. If attachment fails partway through, it attempts to disable that probe and logs the failure. On a recording failure or component destruction during play, it clears the affected session and disables its probes. Normal application shutdown clears the sessions and skips unpatching.

[Patch tests](../Tests/PatchTests.cs) cover early and fallback discovery, duplicate suppression, overloads, nested callbacks, worker exclusion, exception propagation and removal of HitchScope's probes while the original mod patches keep running. See [measurement design](DESIGN.md) for the timing equations and [analysis guide](../AGENTS.md) for interpreting the CSVs.
