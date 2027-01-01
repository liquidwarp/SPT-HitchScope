# HitchScope patch inventory

HitchScope has **up to 16 fixed targets** on SPT 5.0, plus distinct callbacks discovered at runtime. The [four recording switches](../Plugin.cs) default to enabled and take effect on restart. Turning them all off leaves frame, CPU and memory recording active.

## Callback timing

[PatchInstrumentation](../PatchInstrumentation.cs) installs one `CallbackProbe<T>` per eligible method. Its prefix starts a [sample](../PatchMeter.cs) on the Unity thread. Its finalizer closes the sample on return or exception without changing the result. A separate generic slot identifies each callback without a per-call Harmony lookup.

| Recording switch | Targets | Hooks |
| --- | --- | --- |
| `MeasureHarmonyPatches` | `ModulePatch.Enable()` | Prefix discovers declared static SPT prefixes, postfixes and finalizers before Harmony can inline them. |
| `MeasureHarmonyPatches` | Discovered static callbacks | Timing prefix and finalizer on the callback itself, even when several game methods share it. |
| `MeasureManagedUpdates` | Plugin messages, iterator steps and selected helpers | Timing prefix and finalizer. Selected methods also get per-frame totals. |
| `MeasureEftUpdates` | 11 EFT methods below | Timing prefix and finalizer. |

At the first Update, [FrameRecorder](../Plugin.cs) collects loaded plugin assemblies except HitchScope. A fallback scan snapshots registered Harmony callbacks before attaching probes. The registration prefix remains active for later SPT patches. Later registrations that bypass it can be missed.

## Update targets

[Managed discovery](../PatchInstrumentation.cs) scans declared parameterless instance methods in plugin assemblies.

| Declaring type | Methods timed by prefix and finalizer |
| --- | --- |
| `MonoBehaviour` subclass | `void Update()`, `void FixedUpdate()`, `void LateUpdate()`, `void OnGUI()` |
| Compiler-generated `IEnumerator` without `IEnumerable` | `bool MoveNext()`, including manually advanced steps. Time suspended between yields is excluded. |

`Recording.ManagedMethodTargets` accepts comma-separated, case-sensitive `Assembly:Namespace.Type.Method` entries. Use a simple assembly name and a unique declared static or instance method. Clear the setting to disable these extra totals. Selected methods resolve first so a selected Unity message gets one probe. Static SPT callbacks stay in the Harmony group.

The [defaults](../PatchInstrumentation.cs) select BetterBepInEx and MunitionsExpert helpers. Absent plugins are ignored. Missing or ambiguous methods in loaded plugins produce warnings. All discovery paths skip generic types and methods, abstract or bodyless methods and duplicate targets.

[AttachEftTargets](../Plugin.cs) selects these declared instance methods.

| Type | Methods |
| --- | --- |
| `GameWorldUnityTickListener` | `Update()`, `FixedUpdate()`, `LateUpdate()` |
| `GameWorld` | `Update()`, `DoWorldTick(float)` |
| `BotsController`, `BotsList` | `UpdateByUnity()` on each |
| `BotOwner` | `UpdateManual()` |
| `BotMover` | `ManualUpdate()`, `CalcPath(Vector3)` |
| `BotPathFinderCorePoints` | `GoToPosition(Vector3, bool, float, bool, bool, bool, bool, bool)` |

Timings include synchronous calls and waits. Worker threads, later async continuations and transpiler instructions have no separate attribution. Direct calls to a probed method count too. Inlining or an override can bypass a probe. Check the startup log for installed and skipped targets.

## Retention targets

`MeasureInteropRetention` enables up to four [retention targets](../RetentionProbe.cs) independently of callback timing. See [IL2CPP retention](DESIGN.md#il2cpp-retention) for snapshot boundaries and counting rules.

| Target | Hook | Purpose |
| --- | --- | --- |
| `MainMenuShowOperation.ActivatePreparedProfile()` | Postfix | Flag the next Update for a menu snapshot. |
| `ManagedReferenceRoots.GatherRoot()`, falling back to `PrepareRoot()` | Prefix and postfix | Time completed root preparation and read `s_Live.Count` when available. |
| `ClassInjector.Finalize(IntPtr)` | Prefix | Forget the native delegate target before address reuse. |
| `ClassInjector.AssignGcHandle(IntPtr, GCHandle)` | Postfix | Record a delegate method by target address only if the finalization hook attached. |

The last two targets apply only when wrappers lack a `ReferencedDelegate` field. Missing root support leaves other probes available. During play, a failed session removes its own probes. Normal application shutdown clears the sessions without unpatching.

## Test-only hooks

| Target | Hook and source | Purpose |
| --- | --- | --- |
| `Fixture.Existing()` | [Postfix](../Tests/PatchTests.cs) | Check discovery of an already registered callback. |
| `Fixture.Outer()` | [Prefix, postfix and finalizer](../Tests/PatchTests.cs) | Check nested calls, return values and exceptions. |
| `Fixture.Overloaded(int)` | [Prefix and postfix](../Tests/PatchTests.cs) | Distinguish callbacks with the same name. |
| `Fixture.Many()` | [Prefix](../Tests/PatchTests.cs) | Measure repeated calls. |
| `InnerPatch.Inner()` | [Prefix](../Tests/AllocationFixture/InnerPatch.cs) | Check attribution across assemblies. |
| `TestComponent` messages, coroutine steps and `TestWorld.Tick(float)` | [Prefix and finalizer](../Tests/PatchTests.cs) | Check timing across managed and EFT groups. |
| Selected plugin fixtures | [Prefix and finalizer](../Tests/MethodTests.cs) | Check per-frame totals for instance and static methods. |
