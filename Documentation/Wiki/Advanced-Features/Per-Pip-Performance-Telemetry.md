# Per-pip performance telemetry

BuildXL emits per-pip performance records as JSON arrays in the verbose `TopPipsPerformanceInfo` event (`DX14508`), which is written to both local logs and
telemetry. Each message contains a single `ReportingPopulation` stream:

- **`SlowestExecutedSubset`**: Enabled by default. Reports the slowest executed process pips at the end of scheduling.
- **`OutcomeStratifiedPipSample`**: Opt-in and disabled by default. Reports an independent random sample of process pip completions stratified by pip outcome.

Both populations use schema version 2 (`PerPipSchemaVersion: 2`), which exposes structured pip metadata and provenance alongside timing, memory, and I/O fields,
and supports projecting allowlisted pip tags into a `Dimensions` object.

## Reporting populations

The two populations are configured, collected, and capped independently:

| Aspect | `SlowestExecutedSubset` | `OutcomeStratifiedPipSample` |
| --- | --- | --- |
| Default state | Enabled (up to 1 batch per invocation). | Disabled (empty sampling map; no samples emitted). |
| Configuration | CLI flag `/maxNumPipTelemetryBatches:<0..100>` (default `1`). | `logging.pipTelemetrySamplePercentages` in `config.dsc`. |
| Eligible pips | Executed process pips that reach post-processing with process performance counters. | Process pips (`PipType.Process`) on their first completion, for any `PipResultStatus`. |
| Selection rule | Ranked in descending order of effective `PipExecutionMs`. | Independent uniform random draw per completion against the configured percentage for that outcome. |
| Per-invocation batch cap | Configured by `/maxNumPipTelemetryBatches` (`0` disables slowest-pip reporting). | Fixed at 1 message per invocation, separate from `/maxNumPipTelemetryBatches`. |
| Distributed builds | Populated during process post-processing. | Sampled and emitted only by a local build or the distributed orchestrator; distributed workers do not emit samples. |

Setting `/maxNumPipTelemetryBatches:0` disables `SlowestExecutedSubset` without affecting completion sampling. Leaving `logging.pipTelemetrySamplePercentages`
empty disables completion sampling without changing `SlowestExecutedSubset`.

## Configure completion sampling

To sample process pip completions, add `logging.pipTelemetrySamplePercentages` to your BuildXL configuration file (`config.dsc`). Keys are case-insensitive
`PipResultStatus` names, and values are whole-number percentages from `0` to `100`. Omitted outcomes default to `0%`.

```typescript
config({
    logging: {
        pipTelemetrySamplePercentages: {
            Succeeded: 1,
            DeployedFromCache: 1,
            Failed: 100,
        },
    },
});
```

Valid outcome keys are the `PipResultStatus` enum names:

- `Succeeded`
- `UpToDate`
- `DeployedFromCache`
- `NotCachedNotExecuted`
- `NotMaterialized`
- `Failed`
- `Skipped`
- `Canceled`

BuildXL validates `logging.pipTelemetrySamplePercentages` before scheduling in both the standard and dynamic schedulers. Configuration validation fails with
user error `DX7166` (`InvalidPipTelemetrySamplePercentages`) if the map is null, contains an unknown or numeric key (such as `"0"`), repeats an outcome with
different casing (such as `"Succeeded"` and `"succeeded"`), or specifies a percentage outside `0`–`100`.

### Sampling behavior

- **Process pips only**: Non-process pips (`CopyFile`, `WriteFile`, `SealDirectory`, `Ipc`, and graph metadata pips) are never eligible, do not draw random
  numbers, and do not increment sampling statistics.
- **Evaluated once at first completion**: Both schedulers evaluate each process pip once, when it first transitions to completed. Under lazy output
  materialization, a pip that completes as `NotMaterialized` and later materializes outputs on demand is not evaluated a second time. Retryable cancellations
  that re-run a pip are not sampled until the pip reaches a final completion status.
- **No random draws at `0%`**: Outcomes configured at `0%` (or omitted) are still counted as eligible completions, but BuildXL skips random number generation
  and serialization for them.
- **Orchestrator-only in distributed builds**: Only a single-machine build or the distributed build orchestrator evaluates and emits completion samples;
  distributed workers do not.
- **Remote executions normalize to `Succeeded`**: In distributed builds, a process pip that executes and succeeds on a remote worker reaches the orchestrator
  with an output-materialization status (`NotMaterialized`, `DeployedFromCache`, or `UpToDate`). Because the process actually executed, BuildXL normalizes
  those completions to `Succeeded` for both sampling-rate lookup and the emitted `Result` field—so `Succeeded` covers every executed process regardless of
  worker, while `NotMaterialized`, `DeployedFromCache`, and `UpToDate` represent cache hits or incremental skips that did not execute.

## Project pip tags into dimensions

Use `/pipPerformanceDimensions:<key[,key...]>` to copy selected `key:value` pip tags into a structured `Dimensions` object on records in both populations.

For example, running BuildXL with:

```text
/pipPerformanceDimensions:component,stage
```

on a process pip tagged with `component:storage`, `stage:compile:link`, and `private:internal` adds this field to the record:

```json
{
  "Dimensions": {
    "component": "storage",
    "stage": "compile:link"
  }
}
```

### Parsing and projection rules

- **CLI validation**: BuildXL splits the flag value on commas and trims whitespace around each key. Empty keys (such as `component,,stage`), keys containing
  `:`, keys with internal whitespace, and keys containing control characters are rejected as invalid arguments. Passing `/pipPerformanceDimensions` more than
  once replaces the previous key list.
- **Case-sensitive keys**: Tag keys are matched using exact ordinal comparison (`stage` does not match `STAGE`).
- **First-colon splitting**: Each tag is split at the first `:`, and the remainder is preserved verbatim as a string. Values can therefore contain colons (for
  example, `stage:compile:link` yields `"stage": "compile:link"`). Tags without a colon or starting with `:` are ignored.
- **Filtered values**: Empty or whitespace-only values and values containing Unicode control characters (such as newlines or tabs) are ignored.
- **Duplicates and conflicts**: Identical duplicate values for the same key collapse to one value. If a pip carries two different valid values for the same key
  (for example, `component:one` and `component:two`), BuildXL disqualifies that key and omits it from `Dimensions` for that pip regardless of tag order.
- **Omitted when empty**: If no allowlisted key yields an unambiguous value for a pip, the `Dimensions` property is omitted from the record.

> **Telemetry hygiene:** BuildXL does not sanitize, hash, or normalize tag values beyond ignoring blank values and control characters. Allowlist only tag keys
> whose values are suitable for telemetry, and normalize paths or high-cardinality values in build specifications before creating tags.

`/pipPerformanceDimensions` does not change `/telemetryTagPrefix`, which controls aggregate per-tag statistics. The `TelemetryTags` array in each record also
remains unchanged and continues to include only tags prefixed with `telemetry:`.

## Payload envelope and record schema

Each `TopPipsPerformanceInfo` message is a UTF-8 JSON object wrapping an array of records from a single population:

```json
{
  "TopPipsPerformanceInfo": [
    {
      "PipDescription": "Pip1A2B3C4D5E6F7890, compiler.exe (Compile), MyApp.Core, compile, {configuration:\"release\"}",
      "TelemetryTags": ["telemetry:compile"],
      "PerPipSchemaVersion": 2,
      "PipId": 42,
      "PipSemiStableHash": "Pip1A2B3C4D5E6F7890",
      "Tool": "compiler.exe",
      "ToolDescription": "Compile",
      "Semaphores": [
        { "Name": "linker", "Value": 1, "Limit": 4 }
      ],
      "ModuleName": "MyApp.Core",
      "OutputValue": "compile",
      "Qualifier": "{configuration:\"release\"}",
      "Dimensions": {
        "component": "storage",
        "stage": "compile:link"
      },
      "PipExecutionMs": 12450,
      "PeakWorkingMemoryMb": 512,
      "IOReadMb": 18,
      "IOWriteMb": 4,
      "ReportingPopulation": "SlowestExecutedSubset",
      "MeasuredPipExecutionMs": 12450
    }
  ]
}
```

Sampled records include outcome, scheduler timing, and sampling metadata, and serialize unavailable process counters as `null`. For example, a cached process
completion looks like:

```json
{
  "TopPipsPerformanceInfo": [
    {
      "PipDescription": "Pip1A2B3C4D5E6F7890, compiler.exe (Compile), MyApp.Core, compile, {configuration:\"release\"}",
      "TelemetryTags": ["telemetry:compile"],
      "PerPipSchemaVersion": 2,
      "PipId": 42,
      "PipSemiStableHash": "Pip1A2B3C4D5E6F7890",
      "Tool": "compiler.exe",
      "ToolDescription": "Compile",
      "ModuleName": "MyApp.Core",
      "OutputValue": "compile",
      "Qualifier": "{configuration:\"release\"}",
      "Dimensions": {
        "component": "storage",
        "stage": "compile:link"
      },
      "ReportingPopulation": "OutcomeStratifiedPipSample",
      "SamplingPercentage": 1,
      "PipType": "Process",
      "Result": "DeployedFromCache",
      "ExecutionLevel": "Cached",
      "ExecutionStart": "2026-01-15T10:12:34.1200000Z",
      "ExecutionStop": "2026-01-15T10:12:34.1950000Z",
      "PipElapsedMs": 75,
      "WorkerId": null,
      "PipExecutionMs": null,
      "MeasuredPipExecutionMs": null,
      "PeakWorkingMemoryMb": null,
      "IOReadMb": null,
      "IOWriteMb": null
    }
  ]
}
```

### Common fields (`PerPipSchemaVersion: 2`)

BuildXL populates all structured fields directly from pip metadata and provenance; it does not parse `PipDescription` to derive them.

| Field | Type | Presence | Description |
| --- | --- | --- | --- |
| `PipDescription` | string | Always | Display description of the pip. |
| `TelemetryTags` | string[] | Always | Pip tags starting with `telemetry:` (empty array if none). |
| `PerPipSchemaVersion` | integer | Always | Schema version (`2`). |
| `PipId` | integer | Always | Build-local numeric pip ID. |
| `PipSemiStableHash` | string | When non-empty | Formatted 64-bit semi-stable hash (for example, `Pip1A2B3C4D5E6F7890`). Use it to correlate repeated schedules of similar graphs, not as a permanent ID across arbitrary graph changes. |
| `Tool` | string | When non-empty | Executable file name (leaf name of the process executable). |
| `ToolDescription` | string | When set | Tool description declared on the process pip. |
| `Semaphores` | object[] | When non-empty | Declared semaphore reservations, each with `Name` (string), `Value` (requested units), and `Limit` (configured semaphore limit). |
| `ModuleName` | string | When set | Provenance module name. |
| `OutputValue` | string | When set | Provenance output value symbol. |
| `Qualifier` | string | When set | Canonical display string of the pip's qualifier. |
| `Dimensions` | object | When non-empty | Map of allowlisted tag keys to string values configured by `/pipPerformanceDimensions`. |

### Population and measurement fields

| Field | `SlowestExecutedSubset` | `OutcomeStratifiedPipSample` | Description |
| --- | --- | --- | --- |
| `ReportingPopulation` | `"SlowestExecutedSubset"` | `"OutcomeStratifiedPipSample"` | Identifies which reporting stream emitted the record. |
| `SamplingPercentage` | Omitted | integer (`1`–`100`) | Configured selection percentage for the record's `Result`. |
| `PipType` | Omitted | `"Process"` | Pip type name. |
| `Result` | Omitted | string | Normalized `PipResultStatus` name for the completion (successful remote process executions report `Succeeded` rather than their orchestrator materialization status). |
| `ExecutionLevel` | Omitted | string or `null` | `PipExecutionLevel` (`Executed`, `Cached`, `UpToDate`, or `Failed`), or `null` when no performance info exists. |
| `ExecutionStart` | Omitted | ISO-8601 UTC string or `null` | Scheduler-observed pip start timestamp when execution timing is available. |
| `ExecutionStop` | Omitted | ISO-8601 UTC string or `null` | Scheduler-observed pip completion timestamp when execution timing is available. |
| `PipElapsedMs` | Omitted | number (ms) or `null` | Scheduler-observed elapsed time (`ExecutionStop - ExecutionStart`) in milliseconds when execution timing is available. |
| `WorkerId` | Omitted | integer or `null` | Worker ID that executed the process (`0` for the local machine or orchestrator; non-zero for remote workers), or `null` when process counters are unavailable. |
| `PipExecutionMs` | integer (ms) | number (ms) or `null` | Effective process execution time in milliseconds. Reflects the injected duration if a runtime hint was applied; truncated to `int` in `SlowestExecutedSubset`. |
| `MeasuredPipExecutionMs` | integer (ms) | number (ms) or `null` | Measured process execution time in milliseconds (uses the original measured time when a runtime hint overrides `PipExecutionMs`). |
| `OriginalPipExecutionMs` | integer (ms), when injected | number (ms), when injected | Originally measured process execution time in milliseconds. Omitted unless a runtime hint overrode `PipExecutionMs`. |
| `PeakWorkingMemoryMb` | integer (MiB) | integer (MiB) or `null` | Peak working set of the process tree in MiB. |
| `IOReadMb` | integer (MiB, rounded up) | number (MiB) or `null` | Aggregate process-tree I/O read transfer in MiB. Rounded up with ceiling in `SlowestExecutedSubset`; fractional in `OutcomeStratifiedPipSample`. |
| `IOWriteMb` | integer (MiB, rounded up) | number (MiB) or `null` | Aggregate process-tree I/O write transfer in MiB. Rounded up with ceiling in `SlowestExecutedSubset`; fractional in `OutcomeStratifiedPipSample`. |

## Measurement availability and timing semantics

Sampled records explicitly distinguish **genuine measured zeros** from **unavailable measurements**. Real measurements of `0` (such as `0` ms execution time,
`0` MiB memory or I/O, or `WorkerId: 0` on the local machine) serialize as `0`. Unavailable measurements serialize as JSON `null` instead of placeholder zeros.

| Completion scenario | `ExecutionLevel` | Scheduler timing (`ExecutionStart`, `ExecutionStop`, `PipElapsedMs`) | Process counters (`WorkerId`, `PipExecutionMs`, `MeasuredPipExecutionMs`, memory, I/O) |
| --- | --- | --- | --- |
| Executed process, local or remote (`Succeeded`, or `Failed` after running) | `Executed` or `Failed` | Available | Available |
| Cache hit without execution (`DeployedFromCache`, `NotMaterialized`) | `Cached` | Available (real cache-hit elapsed time) | `null` |
| Incrementally skipped without execution (`UpToDate`) | `UpToDate` | Available (real up-to-date check elapsed time) | `null` |
| Pre-execution failure (`Failed` before process execution produced counters) | `Failed` | Available when timed; `null` otherwise | `null` |
| `Skipped` (failed prerequisite or `/cacheOnly` miss) | `null` | `null` | `null` |
| `Canceled` (schedule teardown) | `Failed` | `null` (point placeholder is not marked measured) | `null` |

### Runtime hints (`##bxl[runtimeSecs]`)

When a process pip supplies a runtime override through [runtime hints](Runtime-Hints.md) (`##bxl[runtimeSecs]`), BuildXL preserves both effective and measured
durations:

- `PipExecutionMs` holds the effective (hint-injected) process execution time.
- `MeasuredPipExecutionMs` and `OriginalPipExecutionMs` hold the originally measured process execution time.
- When no hint is injected, `OriginalPipExecutionMs` is omitted and `MeasuredPipExecutionMs` equals `PipExecutionMs`.
- In `OutcomeStratifiedPipSample`, `PipElapsedMs` (`ExecutionStop - ExecutionStart`) always reflects the scheduler's real wall-clock window from pip start to
  completion, separate from any injected `PipExecutionMs`.

## Message budgets, caps, and scheduler statistics

Both populations pack UTF-8 serialized records under BuildXL's per-message UTF-8 byte budget (default `838,860` bytes, ~0.8 MiB). Budget accounting measures
encoded UTF-8 bytes—including the `{"TopPipsPerformanceInfo":[...]}` JSON envelope and comma delimiters between records—rather than character count.

- **Oversized single records**: If one serialized record exceeds the empty-batch capacity, BuildXL drops that record and continues packing subsequent records.
- **`SlowestExecutedSubset` batching**: Candidates are accumulated in a bounded sorted collection sized for `maxNumPipTelemetryBatches + 1` approximate batches
  and emitted in descending `PipExecutionMs` order at the end of scheduling, up to `/maxNumPipTelemetryBatches` messages.
- **`OutcomeStratifiedPipSample` streaming cap**: Selected records stream into a single batch buffer as pips complete without retaining pip objects in memory.
  When a selected record does not fit in the remaining space of the buffer, BuildXL immediately emits the buffered batch—reaching the 1-message cap—and drops the
  overflowing record along with any further selections in the build. Any remaining partial batch flushes after workers finish.

The scheduler reports six counters under `PipTelemetrySample` to make sample completeness observable:

| Statistic | Meaning |
| --- | --- |
| `PipTelemetrySample.Eligible` | Process pip completions evaluated (including outcomes configured at `0%`). |
| `PipTelemetrySample.Selected` | Eligible completions selected by the random draw (before budget and cap checks). |
| `PipTelemetrySample.Reported` | Sampled records emitted in a `TopPipsPerformanceInfo` message. |
| `PipTelemetrySample.Oversized` | Selected records dropped because a single serialized record exceeded the per-message UTF-8 byte budget. |
| `PipTelemetrySample.CapDropped` | Selected records dropped because the 1-message sampled cap was reached. |
| `PipTelemetrySample.Messages` | Number of `OutcomeStratifiedPipSample` messages emitted (`0` or `1`). |

After the end-of-build flush, the counts satisfy `Selected = Reported + Oversized + CapDropped`.

## Guidance for analyzing telemetry

- **Keep populations separate**: Do not combine `SlowestExecutedSubset` and `OutcomeStratifiedPipSample` when computing percentiles or averages. Mixing the slow
  tail into sampled completions skews distributions upward.
- **Stratify and weight by outcome**: Filter `OutcomeStratifiedPipSample` records by `Result`, or weight each record by `100 / SamplingPercentage` when
  aggregating across outcomes configured with different rates.
- **Check drop counters before assuming representativeness**: `SamplingPercentage` records the configured selection rate, not the effective delivered rate. When
  `PipTelemetrySample.CapDropped > 0`, the build hit the 1-message cap and truncated records in completion order, biasing the sample toward earlier-completing
  pips. Account for `CapDropped` and `Oversized` before treating a build's records as representative of the entire build.
- **Preserve `null` versus `0`**: When aggregating `PipExecutionMs`, `MeasuredPipExecutionMs`, `PeakWorkingMemoryMb`, `IOReadMb`, or `IOWriteMb` over sampled
  records, exclude `null` values rather than coercing them to `0`, because `null` denotes unavailable process counters (such as cache hits) while `0` is a real
  measurement.
