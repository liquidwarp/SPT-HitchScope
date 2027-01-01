# HitchScope measurement design

HitchScope records the time between Unity Updates and attributes synchronous work on the main thread. Frame totals include frequent small calls even when none qualify for individual logging. See the [patch inventory](PATCHES.md) for coverage and the [analysis guide](../AGENTS.md) for interpreting CSVs.

## Interval boundaries

[FrameRecorder](../Plugin.cs) starts the session clock during the first Update, once the startup scan finishes. [CsvWriter](../CsvWriter.cs) labels each interval with its opening frame number and closes it at the next Update. Physics ticks and callbacks that finish before that boundary belong to the open interval. LateUpdate provides an intermediate timestamp. Neither timestamp measures screen presentation.

- The opening Update sets `in_raid`. SPT and Fika games count as active at `Started`. The hideout uses a different player owner and stays outside this group.
- The closing Update supplies focus, Unity heap usage and GC mode, and CoreCLR no-GC status. The writer takes differences for thread allocations, GC pauses and collection counts. Each Unity counter has an independent startup check and reports `-1` if unavailable.
- [ThreadSample](../ThreadSample.cs) measures Windows kernel plus user time and cycles from Update to LateUpdate and to the next Update. Missing or decreasing counters yield `-1`. A short interval can read zero CPU time because of scheduling granularity.

The CSV worker takes a [memory sample](../MemorySample.cs) roughly once a second and at shutdown, even if Unity stalls. It timestamps actual reads without filling gaps. The approximate all-thread allocation counter avoids suspending the runtime. Committed bytes come from the last CoreCLR collection and stay unavailable until the first one.

## Nested accounting

[PatchMeter](../PatchMeter.cs) shares cumulative counters across Harmony callbacks, managed methods and EFT methods. The prefix saves them in a value-type sample. The finalizer subtracts completed descendants, including recursive calls, without allocating a stack per invocation.

```text
duration   = elapsed ticks minus measured nested probe work
self ticks = duration minus the increase in completed self ticks
bytes      = change in main-thread allocated bytes
self bytes = bytes minus the increase in completed self bytes
```

For a 10 ms EFT tick containing a 2 ms patch, EFT receives 8 ms and the patch receives 2 ms, after probe adjustments. The frame gap still includes recorder overhead. Probe counters cover entry and finalizer bookkeeping, leaving dispatch and changes to inlining unaccounted for.

| Output | What the meter retains |
| --- | --- |
| Frames | Self costs for every completed call. Each group tracks peak calls and leading assemblies independently for time and bytes. The leading callback belongs to the winning assembly. |
| Callbacks | Individual calls meeting either inclusive threshold, by default 500 µs or 4,096 bytes. A parent can qualify through its children. |
| Methods | Inclusive and self totals for each active [selected method](PATCHES.md#update-targets), regardless of thresholds. `outer_calls` counts entries outside any other selected call. |

At frame close the meter publishes value copies and resets only the counters it used. The writer opens the methods file on its first row. An unfinished interval can have callback details without frame or method totals.

## IL2CPP retention

[RetentionProbe](../RetentionProbe.cs) queues transitions on the same session clock. Outside active raids, the first matching transition below requests a snapshot.

1. `menu` follows profile activation.
2. `raid_end` follows the last active Update.
3. `loading` marks entry into `Running`, `Runned` or `Starting`.
4. `startup` covers the first Update if no other transition applies.

The first active Update increments the raid number and emits only a `raid_start` marker. [RetentionRecorder](../RetentionRecorder.cs) scans weak targets on a separate worker without calling Unity or forcing GC. It cancels stale scans when a raid starts or recording stops. The timestamp marks the request. Only completed scans advance the baseline for `delta`, regardless of phase.

- **Wrappers.** The worker enumerates primary and available displaced pool entries directly to avoid locking and copying the whole pool. Only `wrapper` counts partition `total`. Both `iterator` and `injected` rows describe wrappers already included in `total`. Missing pool access disables snapshots.
- **Delegates.** A native subscription can outlive its wrapper. For native-owned callbacks the recorder keeps only an address and method from handle assignment to finalization. Conversions before attachment are invisible. When wrappers hold delegates directly, the scan reads those fields instead.
- **Asset unloads.** The [root hooks](PATCHES.md#retention-targets) queue the duration and root count on completion, even during raids. `GatherRoot()` includes a CoreCLR collection, so its time can overlap GC pauses. The rest of the unload falls outside the measurement.

## Buffering and failures

The Unity thread writes to independent fixed queues so a burst of callback details cannot exhaust frame capacity. The CSV worker drains and flushes every five seconds and at shutdown. Each full queue drops the incoming row.

| Stream | Usable rows | Effect of a drop |
| --- | ---: | --- |
| Frames | 4,095 | Advance the baseline anyway so the next gap spans one interval. Report losses at shutdown. |
| Callbacks | 32,767 | Increment `dropped_calls` and keep the summary contribution. |
| Methods | 16,383 | Increment `dropped_methods` and keep other accounting intact. |

Retention uses a separate 64-event queue, flushes each event and reports drops at shutdown. A retention failure leaves frame recording running. A main writer error stops recording on the next Update. Shutdown waits up to 1.5 seconds per worker. A crash can lose buffered rows.

## Regression checks

Run `./build.ps1 -Test` offline. [Recorder tests](../Tests/Program.cs) cover interval math, missing counters, retention, CSV output and queue boundaries. [Patch tests](../Tests/PatchTests.cs) check nested attribution, exceptions, probe removal and warmed-up overhead. [Method tests](../Tests/MethodTests.cs) cover selected helpers, repeated small calls and unsupported targets.

Verify Unity counter availability in the client. To estimate recording overhead, compare matching workloads with the relevant probes enabled and disabled.
