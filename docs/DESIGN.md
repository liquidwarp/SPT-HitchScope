# HitchScope measurement design

HitchScope measures SPT 5.0 client Update intervals, main-thread CPU activity and synchronous work in Harmony callbacks, managed plugin updates and selected EFT methods. Frame summaries preserve the totals of frequent small calls. Filtered details preserve individual expensive calls without writing every invocation to disk.

[Analysis guide](../AGENTS.md) · [Harmony patch inventory](PATCHES.md)

## Interval boundaries

[FrameRecorder](../Plugin.cs) reads `Stopwatch.GetTimestamp()` at Update and LateUpdate. The first Update establishes the origin after the startup patch scan. Update N+1 closes interval N and supplies its ending counters. FixedUpdate increments a counter between these boundaries. LateUpdate is a point inside the interval. Neither Unity callback marks screen presentation.

[CsvWriter.Record](../CsvWriter.cs) retains the opening frame number and timestamp. A completed callback takes that number until the next Update advances it. This also places physics work before Update N+1 in interval N. A rejected frame row still advances the baseline, so the next retained gap cannot absorb several missed intervals.

The Unity thread reads both runtimes. CoreCLR allocation and collection counters are cumulative and become deltas when the writer formats a row. The Unity collection count also becomes a delta. Heap occupancy and GC mode remain end-of-interval snapshots. Each Unity memory accessor is tried independently at startup because a release player can expose an interop wrapper whose native call is unavailable. A failed probe supplies `-1`.

### CPU activity

[ThreadSample](../ThreadSample.cs) reads the Windows calling thread at Update and LateUpdate. The writer subtracts the opening sample from the closing and intermediate samples. `GetThreadTimes` supplies kernel plus user time in 100 ns units. Scheduling granularity can make short intervals read zero or exceed elapsed time. `QueryThreadCycleTime` supplies a separate activity counter. Compare cycles with nearby frames on the same machine. Clock frequency and scheduling can change. A failed counter, decreasing value or missing boundary yields -1. No CPU sample identifies a wait reason.

### Memory over time

The CSV worker reads [MemorySample](../MemorySample.cs) about once per second, even when Unity stops updating. The first Update publishes the stopwatch origin. Samples before that point are skipped. Each `memory-<UTC stamp>.csv` row records the actual elapsed milliseconds at the beginning of the read. A late worker takes one current sample and leaves a gap. Shutdown takes a final sample if recording started. Only the worker touches the memory file.

On Windows, [process memory counters](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex) supply the working set and private commit. [GlobalMemoryStatusEx](https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/ns-sysinfoapi-memorystatusex) supplies available physical memory. Failed calls leave their own fields at `-1`.

[`GC.GetTotalAllocatedBytes(false)`](https://learn.microsoft.com/en-us/dotnet/api/system.gc.gettotalallocatedbytes) includes all managed threads, including the recorder. The approximate counter avoids the cost of a precise read. [`GC.GetGCMemoryInfo()`](https://learn.microsoft.com/en-us/dotnet/api/system.gcmemoryinfo) supplies the GC index and committed bytes. Before the first GC, the index is zero and the writer reports `-1` for committed bytes. Sampling never requests a collection.

### IL2CPP retention

From 0.8, `Recording.MeasureInteropRetention` defaults to `true`. Restart after changing it. Match `retention-<UTC stamp>.csv` to the other files by the entire suffix. [RetentionProbe](../RetentionProbe.cs) uses the frame recorder’s stopwatch origin. [RetentionRecorder](../RetentionRecorder.cs) reads managed weak targets on a separate below-normal-priority thread. It never requests a collection or calls Unity.

| Phase | When HitchScope records it |
| --- | --- |
| `startup` | First Update outside a raid, unless a more specific transition occurs on that Update |
| `menu` | Update following main-menu profile activation |
| `loading` | First observed local or co-op game in Running, Runned or Starting status |
| `raid_start` | First active Update. This is a boundary marker only. |
| `raid_end` | First Update after the active game ends, unless the menu is already activating |
| `asset_unload` | Completion of Il2CppInterop’s managed root preparation, including during a raid |

`raid` counts observed starts. Loading before the first raid has index zero. For a snapshot, `elapsed_ms` marks the request and `scan_ms` is the worker’s elapsed scan time, repeated on each row. Group by timestamp and phase. The worker checks both the active state and raid number to discard interrupted or stale requests. A `cancelled` row has no counts. The 64-entry queue skips incoming events on overflow and reports drops at shutdown. Each completed event is flushed independently. Failure of this file leaves the other streams running.

| Kind | Meaning of `assembly`, `name` and `count` |
| --- | --- |
| `total` | All live primary and displaced pool entries observed during the scan |
| `wrapper` | Managed wrapper assembly and type. These rows partition the total. |
| `delegate` | Assembly and method of the managed callback inside a converted delegate reference |
| `iterator` | Assembly and type of the managed iterator inside an interop or BepInEx enumerator |
| `injected` | Assembly and type of other registered injected objects, including components |
| `roots` | Read `root_count` and `prepare_ms` for this asset unload. A missing root count is -1. |

**To look for a leak**, compare successive `menu` snapshots after similar raids. Filter to `kind=delegate`, sum `count` by assembly for each snapshot and inspect the growing methods. Repeat for iterators and injected components. These categories overlap wrapper counts. The assembly identifies the method or type and can be a library shared by several mods. A count measures live references, not bytes or distinct owners.

`delta` compares the same kind, assembly and name with the preceding completed snapshot of **any** phase. It is blank on the baseline. A group that disappears gets a zero count and a negative delta once. For menu-to-menu growth, subtract the menu counts directly. Compare root preparation times with nearby frame gaps and GC pauses. These measures can overlap.

Pool enumeration is concurrent and can include temporary objects awaiting collection. Growth that persists across natural collections warrants investigation. Confirm with a repeatable workload and a control session. Large scans use background CPU and can affect process-wide allocation counters. The pool fields, delegate and iterator layouts and root hook are specific to Il2CppInterop 1.6.26 on EFT 48982. Check the log for unavailable measurements after a runtime change.

## Separate discovery from measurement

| Component | Responsibility |
| --- | --- |
| [Plugin.cs](../Plugin.cs) | Own the Unity callbacks, counter accessors, first-Update scan and shutdown. |
| [PatchInstrumentation.cs](../PatchInstrumentation.cs) | Resolve eligible methods, install and remove probes, assign callback identities and restrict measurement to the Unity thread. |
| [PatchMeter.cs](../PatchMeter.cs) | Measure nested calls and aggregate per-call, per-callback and per-assembly costs. |
| [CsvWriter.cs](../CsvWriter.cs) | Apply the detail filter, associate rows with intervals, buffer records and format the CSVs. |

The recorder resolves names once. It stores raw identifiers until the writer escapes them. A callback's identity comes from its declaring assembly and method. Timing the callback directly keeps the ordinary game method between a prefix and postfix out of both measurements. Synchronous game calls and waits inside a callback remain part of its cost.

## Nested accounting

The three groups share the same cumulative counters. Each keeps separate active methods, assembly leaders, peaks and probe overhead. For example, a managed update that spends 10 ms in a world tick, including 2 ms in a measured patch, adds 8 ms to EFT and 2 ms to patches. The managed group receives only the work outside that tick.

Each invocation carries a value-type sample in Harmony's `__state`. Entry saves the current frame totals, the thread's allocated bytes, the start timestamp and the running probe time. At exit the difference in frame totals represents completed descendants, including recursive calls. This avoids allocating a separate stack for accounting.

```text
duration      = end - start - probe ticks accumulated during the call
self ticks    = duration - increase in frame callback ticks
allocated     = thread allocated bytes at exit - thread allocated bytes at entry
self bytes    = allocated - increase in frame callback bytes
```

Only self costs enter the frame totals. Each child has already contributed its own self cost, so a grandchild is subtracted exactly once from its ancestor's inclusive duration. The detail filter uses inclusive duration and bytes. A slow parent can qualify through its children even when its own self cost is small.

The probe counter measures work from prefix entry to the callback start timestamp and from finalizer entry through accounting and detail enqueueing. Enclosing calls subtract that measured work. The frame gap remains unchanged. Dispatch outside the hooks, timing calls and JIT decisions vary, so subtracting a fixed per-call estimate would introduce a second source of error.

## Three levels of aggregation

[PatchMeter.FinishFrame](../PatchMeter.cs) visits only callbacks used during the interval. Registration reserves list capacity. The first invocation adds a callback to the list, subsequent invocations update its counters, and frame completion resets the touched objects for reuse.

1. Each completed call competes for the global time and allocation peaks.
2. Each callback accumulates self time, bytes and invocation count. Its totals compete within its assembly.
3. The frame records the leading assembly for each metric and that assembly's leading callback. Time and allocation winners are independent.

The CSV contains a value snapshot of those results. The writer can consume it after the next frame has reused the counters. Adding columns should preserve the existing names and units so older sessions remain comparable.

## Bounded recording

The Unity thread is the sole producer for the three queues. One background thread drains independent fixed arrays through [RingBuffer<T>](../CsvWriter.cs). The producer publishes a completed slot by advancing the volatile head. The consumer snapshots the head at the start of each drain and advances the tail only after consuming a slot. One unused slot distinguishes full from empty.

| Stream | Usable rows | Overflow |
| --- | ---: | --- |
| Frame summaries | 4,095 | Skip the incoming summary, advance the baseline and count the drop for the shutdown log. |
| Callback details | 32,767 | Skip the incoming detail, increment the interval's `dropped_calls` and preserve the callback's contribution to the summary. |
| Selected method totals | 16,383 | Skip the incoming method row, increment the interval's `dropped_methods` and preserve frame and callback accounting. |

Selected method counters are allocated during probe registration. They retain inclusive totals and the number of entries at selected-method depth zero. The meter reuses existing per-callback self totals and counts. At frame close, it publishes one value snapshot per active selected callback before resetting counters. Unlike individual call details, these rows have no duration or allocation filter. The writer creates the methods file on the first drain with data. An unfinished final frame has no method totals.

The writer creates new files without overwriting an existing session, writes headers, then drains the queues and flushes the files every five seconds. It reuses a string builder and formats numbers with invariant culture. Independent queues protect summary capacity during a detail burst. A batch can include callbacks from an interval still in progress.

Normal shutdown signals the writer immediately and waits up to 1.5 seconds. A timeout produces a warning. A crash can lose buffered data. A writer error reaches the next Update, which stops recording and requests probe cleanup.

## Regression checks

Run `./build.ps1 -Test` with PowerShell 7.4 or later and the .NET 10 SDK. Pass `-SPTPath` to select an SPT 5.0 installation. After the offline tests, the [local runner](../Tests/Retention/Invoke-ClientTests.ps1) copies the boot files and fresh plugin into a disposable client. It compiles the test plugin separately and runs without a player profile or a server.

The [native scan test](../Tests/ClientRetentionTests.cs) drives the running recorder through a warm-up and three batches of five simulated raid transitions. Each scan must report a fresh item context in the retention CSV. Once the scan finishes, the [test helper](../Tests/Retention/Retention.cs) collects both heaps on the main thread and verifies that the managed wrapper and native owner can die. After warm-up, HitchScope's converted delegate and injected component counts and the client's managed iterator count must stay flat. The heap size is diagnostic only.

[Retention tests](../Tests/RetentionTests.cs) cover method and iterator attribution, disappearing groups, cancellation, queue overflow, unavailable counts and steady active frames. In a disposable client, compare a shared static callback with fresh capturing callbacks. Confirm the creating method and count change, then disable retention and verify that frame recording continues without the retention file.

[Method tests](../Tests/MethodTests.cs) simulate pre-bound window delegates called inside and outside a GUI message, repeated small draws, exceptions, worker calls, absent plugins, unsupported targets and queue overflow.

[Recorder tests](../Tests/Program.cs) cover interval arithmetic, missing counters, CSV quoting, queue wraparound, overflow, batch timing and shutdown. [Patch tests](../Tests/PatchTests.cs) use synthetic callbacks in two assemblies to check attribution and measure warmed-up allocations.

The overhead benchmark compares 10,000 nested calls with probes active and again after removal. Each measurement uses 25 warm-up iterations followed by 31 timed samples. Compare median wall times, parent self time and measured probe time on the same machine. The difference depends on workload and runtime optimization. Offline tests do not establish Unity counter availability or in-raid overhead.
