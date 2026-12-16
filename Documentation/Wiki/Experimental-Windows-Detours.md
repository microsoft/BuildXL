# Experimental pinned-public Detours on Windows

**Unreleased; private candidate validation only.** Current Windows source builds co-deploy
both native generations, retain selected immutable paths/native ownership per process tree and
forward configuration through frontend tools. Native-x64 default/public root and broker execution
have bounded proof, alongside selected pip identities. Worker, external/VM and changed ARM
execution qualification remains with CI/light-up; release requires coordinated generation-specific cache identities.
The BuildXL fork remains the default on every host, including ARM64. ARM-aware routing is
experimental: ARM64/ARM64EC and mixed-tree sandbox acceptance remain incomplete. See the
[runtime design and evidence boundaries](../Specs/WindowsArm64Detours.md).

The first experimental release builds from the locally checked-in Detours source drop. Normal
builds do not acquire upstream Detours source or apply its recorded patch. Runtime opt-in will require
a complete co-deployed package; it cannot upgrade an ordinary older deployment. This guide does not
define a new experimental package identifier.

## Build an isolated co-deployed candidate

Use a Windows source checkout with the [Windows build prerequisites](DeveloperGuide.md#windows),
including the ARM64 compiler and libraries. Cross-compiling the ARM64 payload does not require
an ARM host and does not execute or validate ARM instructions.

From a PowerShell prompt at the repository root:

```powershell
$env:PATH = "$env:SystemRoot\System32\WindowsPowerShell\v1.0;$env:PATH"
$salt = [Guid]::NewGuid().ToString("N")
cmd /d /c ".\bxl.cmd -Deploy Dev -DevRoot Out\Selfhost\PinnedPublicDetours -Minimal -SharedCacheMode Disabled /fingerprintSalt:$salt /server-"
```

The Windows PowerShell path prefix prevents an unrelated `powershell.bat` shim from intercepting
the wrapper. The fresh private salt and disabled shared cache isolate this prototype validation;
disabled shared cache alone does not force local test execution.
Normal deployment mirrors the complete tree containing both implementations to `Out\Selfhost\PinnedPublicDetours`.
It does not replace `Out\Selfhost\Dev` or opt into the public generation.

`-Minimal` compiles the core deployment; it does not run the acceptance suite. Require
`Build Succeeded` and successful deployment. A sharing/subst failure or queued build must
be handled through the normal repository workflow, not a `-NoSubst` workaround.

Key files below are a layout check, **not a list of DLLs to copy individually**:

```text
Out\Selfhost\PinnedPublicDetours\
  bxl.exe
  X64\BuildXLNatives.dll
  X64\BuildXLNatives2.dll
  X64\DetoursServices.dll
  X64\DetoursServices2.dll
  X86\DetoursServices.dll
  X86\DetoursServices2.dll
  ARM64\DetoursServices2.dll
```

Each native DLL has a matching PDB name. The host and both alternative bridges remain x64.
Only the public implementation has a plain ARM64 payload; ARM64EC processes use the x64-compatible
payload, not an ARM64EC-specific DLL.

Filenames and build success alone do not identify a generation. Maintainers should retain
the selected input/copy provenance and compare deployed bridge/payload bytes to the
selected-generation outputs. Static native tests separately verify the ARM64 image role
and ordinal `1`.

## Runtime selection contract

Native tests compile and deploy both implementation-specific fixture families unconditionally.
Their shared cases execute against both families from the same build, and the public writer
and static ARM64 image/ordinal checks need no separate compilation flag.
Managed ARM tests compile independently, choose `WinDetours2` explicitly and expect
`ARM64\DetoursServices2.dll`. Their runtime host checks still require physical Windows 11 ARM64.
The runtime option requires a matching engine and must not be passed to an older input engine.

Runtime selection reuses `/sandboxKind:WinDetours2` to select the public bridge and its
x86/x64/ARM64 payloads from the same package on x64 or ARM64 hosts.
`Default` and `WinDetours` select the fork with an explicitly empty ARM64 manifest slot,
even while the public ARM64 file is present. `None` keeps its existing disablement/forced-monitoring
semantics. No host or file-presence heuristic enables opt-in.

Selected per-tree paths/native ownership and frontend forwarding are implemented.
The existing process-info byte/common helper preserves selection in inspected source.
External/VM/replay execution and real worker qualification remain required; source composition
and forced disk-load proof do not replace them.
See the [runtime contract](../Specs/WindowsArm64Detours.md#runtime-selection-and-native-ownership).
Missing selected components must fail, not fall back to another generation.

For the repository's selfhost wrapper, selecting this custom Dev location also requires
`-DevRoot` on the consuming invocation. Bare `-Use Dev` still selects normal
`Out\Selfhost\Dev`; the wrapper's generic completion message does not change that behavior.
Select the whole coherent managed/native/helper tree; never mix individual files from other revisions.

Runtime selection preserves native-x64 legacy WOW64 routing with either generation;
the architecture-aware route additionally requires captured ARM-host/API eligibility and the
ARM64 payload. Under `WinDetours2`, `/rootMap` also seeds the public bridge's device map, because
injected descendants receive their bridge's mapping rather than inheriting the engine's.

## Current validation and limits

Current co-deployment validation covers both bridges and all payload/PDB names, matching native
link origins, missing-ARM64 sensitivity and affected default plugin/cross-bitness compatibility.
It is not proof of working runtime opt-in or renewed ARM execution.

The constructor fact separately pins default, public and fork paths in one managed process,
including an empty fork ARM64 slot while the public DLL is present. File-presence activation
fails that assertion; omitting the selected public bridge fails with its generation and path.
These controls do not establish keyed process-cache isolation, native ownership or public execution.

The keyed producer fact pins distinct implementation-specific path instances and default/fork reuse under sequential and
concurrent selections. It does not activate the live process cache.
`RootCreationUsesInjectorOwner` separately pins managed owner admission and argument/result
forwarding; bypassing the capability trips its raw-pointer trap before native invocation.
Real default self/root and broker regressions protect the concrete owner path.
`InjectorRetainsNativeBindingForItsLifetime` separately interleaves two controlled native bindings
with distinct pointers/results. Shared dispatch fails its foreign-pointer assertion, and omitted
native destruction fails its call record even when the managed object looks disposed.
This is controlled ownership/release proof, not actual cross-generation selection or execution.
Separate pre-creation characterizations cover native status/error and empty process state with a
null injector, a custom legacy zero-pointer injector and the concrete default owner. Controls
detect ignored custom input and independently lost legacy/owner errors.
These checks do not certify cross-generation native affinity, nonzero foreign pointers,
post-creation cleanup or clean handling of an unloadable payload.

One Windows native test build deploys both fixture families and runs the shared provider and
lifecycle cases against each, including checks of the loaded fixture's identity. The public
import-writer and static ARM64 image-role and ordinal checks run in the same suite.
The x64-named managed assembly discovers the ARM cases on physical x64 and skips them before
fixture startup; the x86-named assembly excludes them at compilation. These checks do not prove
managed opt-in execution or renewed ARM startup.

The unchanged cross-bitness class retains its four active cmd/self/nested-self cases as fork
compatibility. Runtime pairing reuses `CallCreateSelfForWrite` and
`CallBrokered64BitChildFrom32BitProcess`: explicit Default/public rows pin actual payload paths,
normal completion and allowed output reporting. This does not claim renewed public pairing of
all four legacy shapes, and requires no new private fixture option/observer protocol.
`RootMapDeviceMapTest` applies a root mapping in its own parallel group and runs an x86 creator
in each generation: mapped rows write through the drive and route their x86 child through the
broker, while unmapped rows stay local. It applies the mapping directly rather than through
`bxl /rootMap` and runs only in internal builds. `RootMapSeedingTest`, in a separate group, maps
one target through a drive that only the same call maps: the engine and descendants of both
generations must resolve it through the original device map.
Native tests cover controlled architecture/manifest/policy behavior,
generation-provider lifetime and ETW delivery, and static ARM64 deployment/image/ordinal contracts.
The routing and import-error tests control `ProcessMachineTypeInfo` only in their fixtures,
so those assertions still run when the host does not support the query. Detector tests also
check the live result or its exact failure. Product eligibility and the Windows minimum
are unchanged.
A source build or a static ARM64 artifact check is not ARM execution evidence; source-skipped
matrix cases are not executions.

Detours salt/XLG and actual pip-object salt bypass have focused controls. Like other fingerprint
salts, the selection reaches the graph fingerprint only through static pip fingerprints; worker
execution is a separate qualification obligation.

The [neutral-managed-image rule](../Specs/WindowsArm64Detours.md#eligibility-and-classified-injection)
admits I386 PE32 images in actual AMD64 or ARM64 processes only after bounded CLR-header checks
establish IL-only code, no 32-bit requirement and no CHPE metadata. AMD64 children select the
x64-compatible payload; ARM64 children select the classic ARM64 payload. The BuildXL-private writer
receives the actual process machine and promotes the neutral header to the corresponding PE32+
machine, independently of the injector's compile ISA. Other inconsistent evidence still fails
closed; this is not general AnyCPU support or CLR metadata/IL validation.

Controlled reader/classifier and synthetic writer tests protect this bounded rule without executing
ARM64 CLR code. Separately, the recorded original x86-MSBuild compiler recovery on ARM64 proves
broker completion, ARM64 CLR reads and attributed output reports for that neutral compiler.
It does not prove mapping, the complete mixed-process matrix or independent IL validity;
temporary DLL/PDB bytes were not retained.

The ARM light-up procedure uses
`Arm64DetoursTest.Arm64PayloadEnforcesPolicyBeforeMain` to execute a plain ARM64 probe through
the x64 sandbox control plane with the real pinned-public ARM64 payload. Its oracles check image identity,
ordinal `1`, pre-main permitted and denied reads and their matching process-attributed access
reports, against unmonitored same-file controls. A write-enabled row independently checks fixed
output bytes, pre-main write timing and an explicit allowed write-open report for the same child
PID. The unmonitored output is deleted before monitored execution. Sensitivity controls
distinguish late observation, a wrong child image, ineffective enforcement, an ignored
read-expectation selector and a successful child without the required access report.
Independent write controls distinguish late writing, a successful open without bytes and
writing without the explicit report. This is bounded read/write execution proof, not proof
of every earlier CRT action or the full matrix.
Runtime selection and payload-name changes require affected execution revalidation through
the light-up procedures.

Still required for supported ARM rollout:

- Recursive state and its attribution, requested suspension and failure cleanup, extending
  the pre-main permitted/denied-read and permitted-write proof.
- Mixed x86/x64/ARM64/ARM64EC trees, actual broker IPC and mapping-required routes.
- Intercepted calls originating in ARM64EC-compiled code, not merely an x64 managed apphost.
- Classic ARM64 and mixed/brokered route diagnostic collection, end-to-end consumer build
  validation and any workaround-retirement proof.

The ARM-aware capability targets Windows 11 on ARM64; this does not raise the existing
Windows minimum for ordinary users. The complete ARM route matrix, broad performance compatibility
and non-elevated ETW collection are not established by these scoped results.
Bounded failed-unregister notification remains enabled during process termination without
claiming transitive termination safety.

## Default-generation known issues

The default generation keeps its monitoring behavior in this rollout. Only `WinDetours2` fixes
its [known issues](../Specs/WindowsArm64Detours.md#default-generation-known-issues): unreported
x86 system-CRT writes on some ARM64 hosts, stale write attribution through a recycled root
handle, and a failed import update without an error code counting as success.

## Rollback and cache gates

In the completed runtime design, rollback selects `/sandboxKind:WinDetours` or removes the opt-in
consistently on every Windows node in the same complete package. It does not delete the public DLLs,
rebuild, swap helpers or clear caches. The remaining compatibility checks are a release gate.
Rollback to a historical package instead restores the entire coherent package and its compatible
cache identity/policy. Normal `Out\Selfhost\Dev` is unchanged by the build example.

Use normal complete deployment rather than `-PatchDev` or ad hoc overlays.
Running the native tests does not select a consumer's implementation or isolate its caches.
Default/`WinDetours` retain the live base `TwoPhaseV2 = 107` and their existing pip cache keys.
Only `WinDetours2` separates pip entries by physical host architecture, even when the engine
runs under x64 emulation or a pip bypasses the user salt. Matching XLG analyzers use the
recorded producing host, not the machine reading the log. This does not qualify mixed-architecture workers.
Configure every Windows node explicitly for the same normalized selection; the coordinator does
not overwrite worker settings. One shared global version does not distinguish simultaneous
opposite selections.

**Final cache allocation:** Preserve the legacy base identity for this single rollout; new
monitoring behavior is limited to `WinDetours2`. Recheck the target's version before release,
and keep the v2-only salt for that opt-in.
`-DevRoot` isolates a binary location, **not** the consumer's local or shared caches.
Keep fresh private salts and disabled shared cache on candidate invocations.
Do not use the build example as permission to share incompatible consumer cache identities
before that gate is resolved.

A published experimental package must identify its complete artifact and consumer acquisition instructions.
The build recipe prepares co-deployment only; it is not a current
public-generation opt-in. Default changes and consumer-workaround retirement remain separate
from this experimental release.
