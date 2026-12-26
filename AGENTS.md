# Analyzing HitchScope data

Start with the user's symptom and time window. Identify the callbacks that contributed to slow frames and quantify the unexplained time.

## Read the files

Group files in `BepInEx/HitchScope/` by the full `-<UTC stamp>.csv` suffix. Each launch has its own clock starting at the first recorder Update.

| File prefix | What to use it for |
| --- | --- |
| `frames` | Start here. Each row spans one recorder Update to the next, from `end_ms - gap_ms` to `end_ms`. |
| `callbacks` | Individual calls that meet a detail threshold. Available when callback timing is enabled. |
| `methods` | Per-frame totals for `ManagedMethodTargets`. The file appears only after a selected method runs in a recorded interval. |
| `memory` | Process and heap samples about once per second and at shutdown. Keep each sample once, including those in frame gaps or after the last frame. |
| `retention` | [Live wrapper counts and asset-unload timings](#trace-il2cpp-retention). `Recording.MeasureInteropRetention` defaults to enabled independently of callback timing. |

- Use a CSV parser that handles quoted commas and doubled quotes. In PowerShell, use `Import-Csv -LiteralPath` and parse numbers with invariant culture before sorting or comparing.
- Join callbacks and methods by session and `frame`. For large files, select frames first and stream the details once. Aggregate before joining to avoid duplicating frame totals. Align memory and retention by `elapsed_ms`.
- Check the log for skipped probes, dropped events and write failures. Check the CSVs for incomplete rows, gaps, `dropped_calls` and `dropped_methods`. The last interval may have callbacks without a frame summary. Treat missing measurements as unknown.

## Find the hitches

1. Separate intervals by `in_raid` at the opening Update (1 for an active SPT or Fika raid, 0 otherwise) and `focused` at the closing Update (1 in focus, 0 out of focus). Flag transitions. Inventory opened during a raid still counts as in-raid. Use context to identify the map and distinguish menus, loading and hideout.
2. For each comparable stretch, report the interval count, duration, median, p95, p99 and worst `gap_ms`. State any hitch threshold and how often it was exceeded. Group consecutive slow intervals into incidents when reporting hitch counts.
3. Look for small spikes as well as long freezes. Compare each candidate with nearby focused frames in the same phase. For example, a rise from 8.3 to 11.4 ms is a 3.1 ms increase even though it stays below 16.7 ms. Inspect neighboring frames for work that preceded the spike or followed it.
4. Compare `update_to_late_ms` and the remainder `gap_ms - update_to_late_ms` with their usual values. Skip this split when LateUpdate is missing (`-1`). The remainder includes everything up to the next Update. Extra `fixed_ticks` may reflect physics catching up after an earlier stall.
5. Compare `main_cpu_ms` and `main_cycles` to nearby normal intervals. Use `update_to_late_cpu_ms` and `update_to_late_cycles` for the first portion. A long gap with little extra CPU time or cycle growth suggests the thread was waiting or descheduled. Similar increases in CPU time and wall time support sustained execution. Windows charges time in coarse increments, so compare multiple intervals. A zero can reflect rounding and CPU time can exceed wall time on one row. Do not convert cycles to milliseconds. A value of -1 indicates a missing measurement.
6. Rank recurring contributors by how often they coincide with slow intervals and how much their cost rises over comparable normal intervals. Report isolated worst cases separately. Update gaps include waits and frame limiting. They cannot establish display timing.

## Attribute time and allocations

Use the frame summary first. Check `patch_calls` (Harmony callbacks), `managed_calls` (plugin Unity messages and iterator steps) and `eft_calls` (selected game methods). A value of `-1` means measurement was disabled. A zero means no measured callback in that group completed in that interval. Check startup probe counts and skipped methods before drawing conclusions from zeros.

Compare the sum of `patch_ms`, `managed_ms` and `eft_ms` to the gap, and their `*_alloc_bytes` totals to main-thread CLR allocations. Each group excludes measured children across all groups. Compare `*_probe_ms` separately. CPU time, GC pauses and callback wall time overlap.

For both `managed_` and `eft_`, inspect `top_mod`, `top_mod_ms`, `top_callback`, `top_callback_calls` and `top_callback_ms` for recurring work. Check `longest_callback` and `longest_ms` for single spikes. Use `top_alloc_mod`, `top_mod_alloc_bytes`, `top_alloc_callback` and `top_callback_alloc_bytes` for allocation leaders. An EFT scope can include synchronous waits or unmeasured plugin work. The following fields refer only to Harmony callbacks.

| Question | Fields and interpretation |
| --- | --- |
| How much did measured callbacks account for? | Compare `patch_ms` with `gap_ms`, and `patch_alloc_bytes` with `clr_main_alloc_bytes`. These are overlapping measures. Never add the parts to the totals. |
| Which assembly accumulated the most time? | `top_time_mod` and `top_mod_ms` give the winning assembly and total. `top_time_callback`, `top_time_callback_calls` and `top_time_callback_ms` describe the leading method **within that assembly**. |
| Which assembly allocated most? | Use `top_alloc_mod`, `top_mod_alloc_bytes`, `top_alloc_callback`, `top_alloc_callback_calls` and `top_alloc_callback_bytes` independently of the time leader. |
| Was one invocation unusually expensive? | Read `longest_call_mod`, `longest_call_callback`, `longest_call_ms` and `largest_call_mod`, `largest_call_callback`, `largest_call_bytes`. These peaks span all measured callbacks. A single call can allocate many objects. |
| Could profiling affect the finding? | Check `patch_calls` and `patch_probe_ms`. The frame gap includes measured probe work. The callback timings already exclude it. Harmony dispatch and changes to inlining can still affect the result. |

Patch totals, leaders and peaks use **self cost**, excluding other measured callbacks nested inside the call. Divide the leading callback's total by its own positive call count for its mean. The leading method can differ from the method with the largest single call. Empty leader names mean there was no positive measurement for that metric. Summing only winning rows gives a lower bound on an assembly's session cost.

### Read the callback details

- Rows arrive in completion order. Sort by numeric `start_ms` for entry order. Group on `kind` (`patch`, `managed`, `eft`), `mod` (assembly name) and the complete `callback` signature. Preserve overloads. A mod can use several assemblies.
- `duration_ms` and `alloc_bytes` include measured child calls. A row qualifies if **either** reaches its threshold. Defaults are 0.5 ms and 4,096 bytes. The CSV does not record the effective settings. Use supplied settings if known.
- Sum `self_ms` and `self_alloc_bytes` across detail rows. These sums cover only qualifying, retained calls. Use frame summaries for all measured calls. The file contains no parent IDs, and adjusted durations cannot reconstruct an exact call tree.
- **Nested example.** If a 6 ms parent includes a 4 ms child, their self times are 2 and 4 ms. The combined cost is 6 ms. An inclusive sum would give 10 ms.
- **Repeated work example.** A callback invoked 100 times at 0.04 ms and 512 bytes per call contributes 4 ms and 51,200 bytes. It can lead the frame summary with no detail rows at default thresholds.

### Analyze selected managed methods

- Each methods row aggregates all completed calls for one frame, assembly and method, even below both detail thresholds. Use `calls` to normalize per invocation. A single rendered frame can have several GUI events. `outer_calls` counts invocations that began outside all other selected methods. It does not identify a particular parent.
- Sum `self_ms` and `self_alloc_bytes` across the selected methods once per frame. These are already in the managed frame totals. The callbacks file can describe the same invocations. Keep the inclusive `duration_ms` and `alloc_bytes` separate when comparing enclosing work with its children.
- For BetterBepInEx, compare the first `Skin.Build` and later rebuilds with steady frames containing `DrawWindow`. Compare `DrawSidebar`, `DrawContent` and `DrawRow` self costs. An outer `DrawWindow` ran outside the measured host if `MenuHost.OnGUI` was also successfully instrumented. Compare nearby frames without menu draws and check how much of the main-thread allocation delta remains outside all three groups. The probes measure CLR allocations and elapsed time. They cannot identify individual allocation sites or count native arrays.

## Distinguish the two garbage collectors

- **CoreCLR** covers managed plugins and SPT client code. `clr_main_alloc_bytes` measures bytes allocated on the main thread. `clr_pause_ms` is the change in the runtime's cumulative GC pause counter. Check `clr_gen0`, `clr_gen1` and `clr_gen2` separately because the counts overlap. Check adjacent intervals for delayed reporting. A pause can overlap callback time.
- **CoreCLR no-GC regions** show as `clr_no_gc=1` at the closing Update. Check for a change to 0 during a raid and compare nearby collection counts. A sample cannot identify the owner or capture a region entirely between Updates.
- **Unity IL2CPP** reports a collection-count delta in `unity_collections`, heap occupancy in `unity_used_bytes` and mode in `unity_gc_mode` (0 disabled, 1 enabled, 2 manual). A value of `-1` means unavailable. A constant zero can also be inconclusive. Heap changes do not measure bytes allocated, and collection counts give no pause duration.
- Look for allocation pressure across the lead-up to an incident. An allocation spike or a coincident collection alone cannot identify which mod caused a pause.

## Trace memory growth

Use the first and last samples inside each raid and report their actual time span. For rates, divide changes by elapsed time. The last sample can be less than a second after the previous one. Treat `-1` as unavailable.

- `process_working_set_bytes` tracks resident game process memory, including shared pages. `process_private_bytes` tracks private commit, which can include nonresident pages. `system_available_physical_bytes` measures remaining physical memory across the machine. These measures overlap.
- `clr_total_alloc_bytes` is the approximate cumulative allocation count across all CoreCLR threads. Subtract two readings for allocation volume, including the main thread. This is not retained memory. Never add it to the working set or to `clr_main_alloc_bytes`.
- `clr_committed_bytes` is the CoreCLR heap commit reported for `clr_gc_index`. Index 0 means no GC has reported yet. An unchanged index can leave the same snapshot throughout a no-GC raid. Compare the process counters for live growth and `unity_used_bytes` in the frame file for Unity heap occupancy.

## Trace IL2CPP retention

Use [retention snapshots](docs/DESIGN.md#il2cpp-retention) to distinguish three questions. Allocation counters measure how much code allocated. Snapshot counts show which wrappers were still live when sampled. GC pauses and root preparation timings measure costs that may accompany that growth.

1. Group rows by session, `elapsed_ms`, `raid` and `phase`. Compare complete `menu` snapshots after similar raids. Use `startup`, `loading` and `raid_end` to narrow down when growth occurred. The raid number counts observed starts, so loading before the first raid has index zero. A `raid_start` boundary or a `cancelled` scan supplies no counts. Exclude incomplete snapshots and flag missing transitions.
2. Check `kind=total` against the sum of `wrapper` counts. For attribution, filter to one kind at a time, sum `count` by `assembly` within each snapshot, then drill into `name`. Use `delegate` for callback methods, `iterator` for managed iterator types and `injected` for other injected types such as components. Iterator and injected counts overlap the wrapper totals. Delegate counts track native targets from observed handle assignment until finalization, independently of wrapper lifetime. A shared library can supply a method used by several mods.
3. Subtract the earlier menu count from the later one. `delta` compares the same kind, assembly and name with the previous completed snapshot of **any phase**. It is blank on the baseline. A disappearing group gets one zero count and a negative delta. For example, counts of 100 at menu, 180 at loading and 210 back at menu give growth of 110 across the cycle even though the last delta is 30.
4. Look for repeated growth after warm-up across comparable cycles with natural collections. Check `clr_gen2`, `unity_collections` and `unity_gc_mode`. Scans run concurrently and never force GC. Eligible injected objects can require two IL2CPP finalizations without an intervening pointer read before managed code takes over. Temporary objects awaiting collection and caches filling to a plateau can explain early increases. A repeatable workload and a matching control session strengthen attribution.
5. For each `asset_unload` row with `kind=roots`, compare `root_count` and `prepare_ms` across similar unloads. Treat -1 as an unavailable count. Match the interval from `elapsed_ms - prepare_ms` to `elapsed_ms` against frame gaps and `clr_pause_ms`. `GatherRoot()` requests a CoreCLR collection. Its pause can overlap preparation, so do not add those times. Only completed calls produce timings. A missing row cannot establish where a freeze occurred.
6. Count `scan_ms` once per snapshot. It repeats on every row and measures the background scan. Its `elapsed_ms` marks the request, so the worker may start later. Consider worker CPU and allocations when interpreting process-wide counters. Do not charge the scan duration to the Unity thread.

## Report the evidence

For retention investigations, rank suspected contributors by net growth per observed raid within each kind. Give the baseline and final counts, number of comparable cycles, leading methods or types, collection evidence and confidence in attribution. Report changes in root preparation time separately. State whether a control reproduced the trend and what remains unverified.

Lead with the strongest supported finding. For each important incident, give the session, elapsed time, frame range, observed gap, local baseline, measured patch contribution, relevant GC signals and data gaps. Separate observations from hypotheses. For example, if an 80 ms interval contains 2 ms of measured patches, the leading callback explains little of the gap even if it dominates those 2 ms.

Callback timing covers synchronous main-thread work inside the [probed methods](docs/PATCHES.md). Unmeasured time can include other mod code, EFT, Unity, scheduling or GPU waits. Leave it unattributed unless independent evidence identifies it. When comparing sessions, match workload and phase, normalize counts by time, and state differences in measurement coverage.

See [measurement design](docs/DESIGN.md) for the calculations and [patch inventory](docs/PATCHES.md) for coverage limits.
