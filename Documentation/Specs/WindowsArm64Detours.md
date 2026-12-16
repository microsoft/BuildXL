# Windows ARM-aware Detours

**Runtime opt-in architecture.** Current Windows
deployments contain both generations, with the BuildXL fork still selected by default on every
host, including ARM64. Per-process immutable paths, matching native ownership and frontend-tool
forwarding are implemented, with bounded native-x64 default/public root and broker execution proof.
Selected pip identities have focused proof. Worker, external/VM and changed ARM execution
qualification remains with CI/light-up;
release requires coordinated generation-specific cache identities.
This document does not define a published experimental package or full ARM support.

The first experimental release uses the locally checked-in Detours drop. Normal builds do not
fetch upstream source, apply its recorded patch, or refresh it automatically.

## Goal and scope

Allow a BuildXL-monitored Windows process tree to contain x86, x64, ARM64EC and classic ARM64
children without choosing a monitoring DLL from the parent's architecture alone. Preserve
process/file-access reporting, recursive state, mapping, failure cleanup and requested suspension.
Launching a child successfully is not sufficient evidence of sandbox correctness.

An explicitly experimental opt-in release is distinct from full ARM acceptance.
The hardware-independent evidence below is narrower than ARM execution and consumer validation.
Supported ARM rollout, a default change and consumer-workaround retirement remain separate
decisions requiring the deferred execution evidence.

## Control plane and payload roles

Keep `bxl.exe`, both alternative native bridges and the existing per-pip injection broker x64.
Do not add an ARM64 host or a second broker. Every suspended child is classified independently.

| Payload role | Required DLL identity | Target process class |
| --- | --- | --- |
| x86 | PE32, I386 | X86 |
| x64-compatible | PE32+, AMD64, no CHPE metadata | X64 and ARM64EC |
| ARM64 | PE32+, plain ARM64, no CHPE metadata | Classic ARM64 |

ARM64EC is a distinct process class, not a fourth payload role. The design relies on exported
Windows API detour points retaining x86-64 fast-forward entry sequences for ARM64EC callers.
Direct non-exported ARM64EC targets would require a separate design review.

ARM64X describes an image container/view, not another process class. Retain observed process
machine, image machine and CHPE evidence; do not invent an ARM64X process identity.

## Eligibility and classified injection

The new route requires the current three-path injector state, a nonempty ARM64 payload path,
captured native-host machine ARM64 and `ProcessMachineTypeInfo` support. It targets Windows 11
on ARM64 without raising the minimum Windows version for ordinary BuildXL users.
`IsWow64Process2` supplies native-host eligibility even when the x64 host is emulated.

The fork implementation has no ARM64 payload and must keep its third path empty even when the public
ARM64 DLL is deployed beside it. Neither file presence nor an ARM host implies opt-in.
The opted-in generation on a native x64 host also remains ineligible. Ineligible attempts keep
the legacy WOW64 route; neither new diagnostic-provider acquisition nor outcome preparation
belongs on that branch. Existing legacy payload registration is unchanged.

```text
suspended child
  -> owning context classifies the process/main image
  -> selects the matching payload and plans one route from the injector's capabilities
     Local: validate the payload, update imports and propagate recursive state
     Remote: hand off to the existing broker, which repeats classification and planning
             and validates its own payload on its Local route
  -> caller resumes only after successful injection/setup
```

| Injector build/ABI role | Local targets | Broker-required targets |
| --- | --- | --- |
| x64-compatible | X86, X64, ARM64EC, ARM64 | Any target when forced or required by another capability |
| X86 | X86, unless a broker-only condition applies | X64, ARM64EC, ARM64 |
| ARM64 | ARM64 without a mapping handle | X86, X64, ARM64EC; mapping-required ARM64 |

An eligible x86 requester delegates a non-WOW64 child before trying to read a wider image or
validate its payload locally. The x64 broker reopens and independently classifies that child.
The existing request still carries event names, inherited-handle state and child PID, not an
architecture field. The broker entry retains non-inherited mode so it duplicates its own handles.

The pinned-public classified-local path uses the integration-private
`BuildXLDetourUpdateProcessWithDllEx`. The BuildXL-fork
classified-local path returns `ERROR_NOT_SUPPORTED`; ordinary default deployments never become
eligible merely because the managed/native contract now has three slots.

An actual AMD64 or ARM64 process can retain an I386 PE32 main image for neutral CLR execution.
The bounded image reader recognizes this exception only with an in-image CLR directory,
a complete CLR header whose declared size fits that directory, IL-only set and
32-bit-required clear. With no CHPE evidence, AMD64/I386 selects X64 and the x64-compatible
payload; ARM64/I386 selects ARM64 and the classic ARM64 payload. The private writer receives
the owning classification's actual process-machine WORD and promotes the neutral header to
the matching PE32+ machine, rather than choosing from the injector's compile ISA.
Retain both raw machine values; do not relabel the on-disk I386 file or admit arbitrary
mismatches. Native, mixed-mode, required-32-bit and malformed mismatches remain rejected.
This is a bounded neutral-image exception, not general AnyCPU support or CLR metadata/IL validation.

On native x64, the legacy injection path already handles this CLR conversion without the
ARM-host classifier. Selecting the experimental generation does not enable that classifier on x64.

## Contracts and failure behavior

- The managed manifest writes padded ASCII paths in x86, x64, ARM64 order. Native validation
  accepts supported two-/three-path layouts and bounds every offset and terminator.
- The injector owns path copies and propagates all three through recursive payload state.
  The original two-path creator remains ABI-compatible; the new creator carries three paths.
- Payload validation uses non-executing image mapping and checks the required role before
  mutation, in the context that changes the child: a requester routed to the broker does not
  validate, and a planner rejection precedes validation. Ordinal `1` is a separate
  deployment/fixture obligation, not part of that validator.
- Unsupported or invalid eligible targets fail while BuildXL still owns the suspended child.
  Do not silently disable monitoring or fall back to architecture-blind injection after a
  classification/validation failure.
- Preserve the caller's `CREATE_SUSPENDED`, mapping/handle semantics, job setup, termination
  of never-started children on failure, and separate reporting of termination failure.
- Keep the broker protocol and its existing event-level result. Detailed stage errors stay
  exact in the context that owns them; the protocol does not newly transport every Win32 error
  back to the requester.
- Co-deploying complete generations is supported; crossing their native injector ownership or
  mixing product revisions is not. New managed code paired with an older bridge can fail at
  the new entry point.

## Source and coherent deployment

`config.dsc` selects the checked-in public snapshot through `ThirdParty_detours`.
`PinnedPublic\Detours.dsc` builds it beside the retained BuildXL fork and adds the BuildXL
integration layer. The bounded upstream-candidate adapter instantiates the existing PE32 writer
in a 64-bit build and selects it using the target width, including the corresponding CLR guard.
Its BuildXL-private entry carries the actual process machine for neutral-image promotion;
the public Detours entry retains its signature and legacy compile-ISA behavior.
It adds no public Detours API. See the [source record and maintainer checks](../../third_party/detours/README.md).

Windows deployment now includes native binaries for both independently linked implementations and matching PDB names:

| BuildXL fork | Pinned public |
| --- | --- |
| `X64\BuildXLNatives.dll` | `X64\BuildXLNatives2.dll` |
| `X86\DetoursServices.dll` | `X86\DetoursServices2.dll` |
| `X64\DetoursServices.dll` | `X64\DetoursServices2.dll` |
| No ARM64 payload | `ARM64\DetoursServices2.dll` |

The independently linked DLL/PDB outputs use these same names and retain their CRT policies;
`deployment.dsc` deploys them without renaming. ARM64 cross-tools are an ordinary Windows
packaging prerequisite, not proof of ARM execution. See the [public Windows build prerequisites](../Wiki/DeveloperGuide.md#windows)
for the required Visual Studio components. Existing Windows host guards remain.

Native tests always build and deploy both implementation-specific bridge/payload fixtures and
the public import-writer helper. Shared fixture cases execute against both implementations
from one test build; ARM64 image/ordinal checks run without executing ARM instructions.
Managed ARM subjects compile independently, select `WinDetours2`
explicitly and expect the `2`-suffixed payload. Their native probe is lazily deployed only for
Windows-host/win-x64/x64 managed tests and built for ARM64; execution still requires a physical
Windows 11 ARM64 host.
Publish complete coherent managed/native/helper trees, never individual replacement DLLs.
See the [experimental build and runtime-selection status](../Wiki/Experimental-Windows-Detours.md)
for the current build recipe and remaining release gates.

## Runtime selection and native ownership

`WinDetours2` is appended to the existing byte-valued `SandboxKind` enum without renumbering
existing values. `BinaryPaths` accepts an explicit
kind for immutable implementation-specific paths and selected-component availability checks. Two fixed lazy entries
produce independently keyed paths. An internal root-creation capability delegates default root
creation to its injector owner without changing public `IProcessInjector` or the null/custom fallback.
That owner retains one readonly native-method capability for creation, root creation, injection and
destruction. Two fixed bindings and their keyed producer retain the selected native owner;
`SandboxedProcess` captures the selected immutable paths from process info and carries them into
tree startup. Root errors are captured immediately by the owning binding.
Runtime selection reuses `/sandboxKind` and process-info
configuration rather than adding a second Boolean or environment-driven production selector.
The new kind is Windows-only, including direct API use.

| Setting | Windows selection |
| --- | --- |
| `Default` or `WinDetours` | Fork bridge and x86/x64 payloads; explicitly empty ARM64 path and directory |
| `WinDetours2` | Public bridge and x86/x64/ARM64 payloads; ARM routing still requires host/API eligibility |
| `None` | Existing disabled-sandbox and forced-sandboxing behavior; not an opt-in alias |

Retain one implementation and immutable paths for each process tree, with independently keyed immutable/lazy path
caches. Sequential or concurrent opposite selections in one managed process must not contaminate
each other. Default path/native selection must not discover or initialize the public implementation.
Missing or unloadable selected components must fail with the selected generation/path, without
falling back to another implementation or unmonitored execution.

Use two fixed P/Invoke bindings. The injector owner selects the implementation for
`DetouredProcessInjector_CreateWithArchitecturePaths`, root `CreateDetouredProcess`,
`DetouredProcessInjector_Inject` and `DetouredProcessInjector_Destroy`, including failure cleanup
and finalization. Root creation obtains that binding from the owner; no native pointer crosses
implementations. Keep unrelated utility imports on the original bridge, the existing per-pip
broker/request unchanged and the recursive manifest at three payload paths.

Each injector propagates only its own bridge's `RemapDevices` mapping, and children do not inherit
their creator's device map. `/rootMap` therefore applies the engine mapping through the fork binding
unconditionally and, only for `WinDetours2`, first seeds the public binding from the same pre-apply
device map. The public bridge retains its map for its injector without applying it, so both
bridges resolve targets through the original device map.

## Configuration and cache compatibility

Reuse configuration cloning and the existing sandbox-kind byte in `SandboxedProcessInfo`
serialization. The inspected external tool/VM producers retain that format, and the common helper
preserves the kind through preparation and factory startup. The standard helper uses the complete
co-located deployment; arbitrary relocated or older helpers are not covered. Actual selected
external/VM execution and replay qualification remains required.
`FrontEndUtilities.RunSandboxedToolAsync` requires explicit kind forwarding while retaining forced
monitoring and existing Unix behavior.
Managed feature tests select their subject's kind explicitly; a fixture build flag or the outer
build driver's selection is not the subject's runtime selection.

Require every Windows coordinator and worker to be explicitly configured for the same normalized
generation; never overwrite a worker's selection.

The graph fingerprint does not record the selection directly. Like other fingerprint salts
(for example, the Linux EBPF sandbox), the `WinDetours2` salt is part of the static pip
fingerprints, so it changes the graph fingerprint only when static fingerprints are computed,
such as with incremental scheduling. Incremental scheduling identifies pips by static
fingerprint, so changing the selection makes every pip dirty and it goes through a cache lookup
with its generation-specific key. The fork's identities are unchanged.

Both implementations use the live `PipFingerprintingVersion.TwoPhaseV2` value (`107`).
The legacy fork does not receive a new base-version bump for this rollout.
Only `WinDetours2` adds the implementation salt and physical host architecture to pip
fingerprints. Both survive user-salt bypass: an x64 engine on ARM64 uses the ARM64 key,
not the x64 key. This also applies to a .NET Framework caller constructing salts from the
net472 Pips library: Windows supplies the native machine, not the CLR's view of the OS.
The XLG build-session event records the kind and, for `WinDetours2`,
the producing host architecture so matching analyzers can replay it on another host.

Keep new monitoring behavior exclusive to `WinDetours2` in this rollout. Advance the base
version only for cache compatibility changes affecting the fork or shared format, and advance
the separate salt for changes specific to `WinDetours2`.
Use matching engine/analyzer/helper deployments. Use fresh private salts and disabled shared
cache for candidate validation.

Runtime rollback selects the fork consistently on every node in the same
complete package. It does not delete DLLs, rebuild, swap helpers or clear caches.
Cache compatibility and execution qualification are separate release requirements.

## Default-generation known issues

The default (fork) generation retains the following known issues, which only `WinDetours2` fixes:

- **Unreported x86 system-CRT writes on some ARM64 hosts.** The fork hooks only the kernel32
  `CreateFileW` import. Where an x86 process's `KernelBase!CreateFileW` is a distinct entry, as
  with the CHPE system DLLs of some Windows on ARM images, writes through the system CRT are not
  reported: a required declared output fails with `PipOutputNotAccessed`, and a write into a
  shared opaque directory can be missing from the pip's outputs. `WinDetours2` also hooks that
  entry in x86 processes.
- **Stale attribution through a recycled root handle.** If a file handle closes without the
  sandbox observing the close, and its value is reused for a pipe that roots a relative open, the
  fork resolves the open against the old file and reports a write to it. `WinDetours2` checks the
  root handle's current type and resolves a pipe root natively.
- **Import update failing without an error code.** If the payload import update fails but leaves
  last-error 0, the fork treats it as success and the child resumes unmonitored. No fork writer
  path is known to do this; the public writer has one, so `WinDetours2` reports
  `ERROR_INTERNAL_ERROR` instead.

## Additive diagnostics and lifetime

Keep existing Detours records and the native/managed report pipe unchanged. The cache's sandbox
kind is carried in the existing XLG build-session event, separate from ARM diagnostics.
Eligible ARM-routing attempts emit an additional outcome through the existing Detours ETW provider,
using the owning child classification, selected payload/validation, route, stage, known PID and injection result.
Distinguish injector build role from its actual process class. Mark broker-deferred evidence
and undetermined ARM64X/view identity explicitly instead of querying or guessing a child again.

The diagnostic producer calls `BuildXLDetourTraceInitialize` only after captured eligibility.
An existing legacy handle is borrowed, not adopted. Lazy acquisition caches its first result,
including failure, until module unload. Registration uses private output storage followed by
atomic publication; raw and legacy readers use scalar snapshots of the same slot.
The ARM outcome uses the shared Detours writer to check enablement before formatting and
return the status of the complete UTF-16 write. The existing formatted messages are unchanged.

Release only registration owned by that lazy path, through terminal cleanup after users quiesce.
Bridge unload and the controlled payload detach body have separate proof. Diagnostic errors retain
the injection result and caller last-error. Bounded failure handling attempts one short
same-provider record, then only the existing debugger-attached, no-break fallback.

**Retained limitation:** failed-owned-unregister notification also remains enabled during
process termination. Normal unload, controlled detach and bounded callback tests do not prove
transitive termination safety or forward progress for that chain.

## Evidence boundaries

| Evidence | Establishes | Does not establish |
| --- | --- | --- |
| Unconditional Windows co-deployment guard and missing-ARM64 control | Both bridges and all five payloads/PDB names, matching DLL link origins and stale-depot omission sensitivity; affected default plugin/cross-bitness compatibility | A working runtime selector, selected-public execution or renewed ARM execution |
| `FileAccessManifestTreeTest.SelectsBinaryPathsPerWindowsDetoursGeneration` and path controls | Explicit default/public/fork constructor paths, fork empty-slot isolation despite the public ARM64 file, and selected-public-bridge absence failure naming its generation/path | Keyed process-cache isolation, native ownership, unloadable-component handling or public process execution |
| Runtime-selected `CallCreateSelfForWrite` and `CallBrokered64BitChildFrom32BitProcess` | Native-x64 default/public root and wider-child broker payload paths, normal completion and allowed output Writes, with ignored-selection controls | ARM execution, independent child-PID identity, concurrency, failure cleanup or cache/worker compatibility |
| `RootMapDeviceMapTest` mapped and unmapped x86-creator rows | Native-x64 internal-build mapping ownership: after the `WinDetours2` apply, a creator in each generation writes through the mapped drive and routes its x86 child through the broker, while unmapped rows stay local; the fork row is the positive control and an omitted public seed fails the public row | `bxl /rootMap` end-to-end execution, default-path public non-initialization, ARM mapping-required routes or non-internal builds |
| `RootMapSeedingTest` chained-target mapping | Native-x64 internal-build seed order: when one target is on a drive that only the same call maps, the engine (fork map) and descendants of both generations (each bridge's seed) lack the chained drive and keep the direct one; applying the public map fails the engine check, seeding after the fork apply fails the `WinDetours2` descendant check, and inverting the generation gate fails the Default descendant check | Handle-width failure reporting, targets on pre-existing `subst` drives, `bxl /rootMap` end-to-end execution, ARM or non-internal builds |
| Frontend-helper and MSBuild/JavaScript/Ninja/DirectGraph caller controls | Configured-kind forwarding through real tool execution, with module observations and ignored-forwarding sensitivity | Every possible graph tool, external/VM execution, ARM execution or cache/worker compatibility |
| Detours salt/XLG and pip-object bypass controls | Default/fork equivalence and opt-in-only salting through real XLG reconstruction and both pip-fingerprint producers | Process execution, worker compatibility or a shipping identity allocation |
| Current `Arm64DetoursTest` compilation/discovery | The x64-named assembly discovers the ARM cases and skips them on physical x64 before startup; the x86-named assembly excludes them at compilation | Renewed execution of the changed runtime-selection, payload-name, plugin or policy oracles |
| Unconditional Windows native suite | One build deploys both independently linked fixture families and runs the shared provider/lifecycle cases against each, alongside the public import-writer and static ARM64 checks | Product runtime selection or ARM instruction execution |
| Native architecture/planner, manifest and policy tests | Role/routing tables, captured eligibility, bounds, and controlled machine queries with real image reads, forwarding and staged errors | Actual ARM instructions or broker IPC completion |
| Pinned ARM64 deployment, image-role and ordinal tests | The deployed artifact is a plain ARM64 DLL with ordinal `1` | Loading it, pre-entrypoint initialization or monitoring |
| Recorded pre-runtime `Arm64DetoursTest.Arm64PayloadEnforcesPolicyBeforeMain` | On Windows 11 ARM64, x64 control runs a plain ARM64 child with the real plain ARM64 payload; pre-main permitted/denied reads and a permitted write have matching process-attributed reports, with independent output-byte checks and unmonitored controls whose output is removed before monitored execution | Current runtime-selection implementation, recursive mixed trees, requested suspension, failure cleanup, brokered mapping or ARM64EC |
| Actual-generation provider/ETW cases | Registration, quiescent unload, complete raw strings and independent legacy-reader delivery on native x64 | Forced CPU contention, release during use, unprivileged collection or ARM policy execution |
| Payload-source detach fixture | Newly owned cleanup before fallback unload under controlled attach | Full payload attach/hooks, loader-lock or termination safety |
| Unchanged `DetoursCrossBitnessTest` cmd/self/nested-self cases | Current fork compatibility; recorded pre-runtime debug/net10.0 evidence separately covered both source-selected generations | Current public pairing of all four legacy shapes, source-skipped x86-parent cases, ARM routes, mapping/forced-remote coverage or broad performance compatibility |
| `ProcessArchitectureTests.ClassifiesNeutralManagedImagesFor64BitProcesses` | Actual bounded reader and classifier on controlled PE32/CLR data for AMD64 and ARM64, including native/mixed-mode/required-32-bit/malformed/CHPE rejection | Detector evidence forwarding, successful CLR injection or arbitrary CLR metadata/IL validity |
| `ProcessInjectionImportWriterTests.PromotesNeutralManagedImageForExplicitTargetMachine` | The actual writer checks requested machine/magic, I386 no-promotion, unchanged rejected bytes and legacy public-entry semantics in a private synthetic child allocation | Real-image rewrite/resume, CLR startup or independent import/undo/raw CLR-flag correctness |
| Recorded original x86-MSBuild compiler recovery on ARM64 | Actual x86-to-neutral-ARM64 broker completion, ARM64 CLR reads and attributed output reports | Mapping, the full mixed-process matrix or retained temporary DLL/PDB bytes and IL validity |

The test sources are under [native sandbox tests](../../Public/Src/Sandbox/Windows/UnitTests),
[managed cross-bitness tests](../../Public/Src/Engine/UnitTests/Processes/DetoursCrossBitnessTest.cs),
and the [managed ARM64 test](../../Public/Src/Engine/UnitTests/Processes.Detours/Arm64DetoursTest.cs)
with its [native probe](../../Public/Src/Sandbox/Windows/Arm64DetoursTests).
Keep static data tests, controlled substitutions, actual native delivery and real sandbox
integration as distinct proof scopes. Runtime pairing reuses the explicit root/broker controls;
the legacy cross-bitness class remains fork compatibility. Source-selected ARM execution predates
co-deployment; current physical-x64 host-admission skips do not renew that execution proof.
Revalidate changed ARM selection and fixture inputs through CI/light-up.

## Remaining acceptance and release gates

The ARM64 fixture supplies scoped pre-main initialization/enforcement, permitted/denied-read
reporting and permitted-write bytes/reporting proof, not proof of every earlier CRT action or
the complete route matrix. ARM acceptance still needs recursive mixed trees and their
attribution, requested suspension, failure cleanup and brokered mapping. ARM64EC proof must originate
intercepted calls from ARM64EC-compiled code, not merely an x64 managed apphost.
Classic ARM64 and mixed/brokered diagnostic collection and end-to-end consumer build validation
also remain required before supported ARM rollout.

Experimental package publication must identify the complete artifact and acquisition instructions,
default-off scope, servicing, rollback and limitations.
Broad mainstream and older-OS execution validation belongs to CI and the established light-up procedures.

Before merge or publication, recheck the base version against the live target branch and confirm
the final cache identities for the complete package: live base `107` for Default/`WinDetours`,
and `107` plus the separate `WinDetours2` salt for the opt-in. Private validation salts do not
define those identities.
