# Copilot Instructions for BuildXL

## BuildXL context

BuildXL is a distributed, cached, incremental build engine. Frontends construct
a pip graph, then the scheduler executes it. Pips declare inputs and outputs,
and sandboxed file-access monitoring enforces those declarations. Build
correctness and caching are content-based rather than timestamp-based.

Important concepts:

- A pip is a node in the build DAG, such as a process, copy, write, service, or
  IPC operation.
- Frontends include DScript, MSBuild, JavaScript, Ninja, NuGet, and Download.
- Qualifiers parameterize builds, commonly by configuration and platform.
- Sealed directories declare directory contents in advance so directory
  dependencies can be cached safely.

Primary references:

- [Developer guide](../Documentation/Wiki/DeveloperGuide.md)
- [Core concepts](../Documentation/Wiki/CoreConcepts.md)
- [DScript guide](../Documentation/Wiki/DScript/Introduction.md)
- [Module system](../Documentation/Wiki/Modules.md)

## Report build-engine issues; do not hide them

This repository develops the BuildXL (`bxl`) build engine itself, not just a
project that uses it. Failures and unexpected behavior encountered while
building or testing are valuable evidence of engine defects, broken modes, or
performance regressions.

Report failures and anomalies to the user with the command, configuration,
symptoms, and relevant logs or measurements. Distinguish expected behavior
(such as the worktree build queue described below) from suspected defects, and
state uncertainty rather than silently dismissing it as an environment issue.

Do not silently work around an issue to get a successful build or test run.
For example, do not switch build modes, disable caching or sandboxing, reduce
parallelism, or skip failing tests to hide a failure or performance regression.
Diagnose and fix the root cause when it is within the task's scope; otherwise
report the blocker. Get the user's approval before applying a workaround, and
keep the original issue visible even if an alternative path succeeds.

## Build definitions and DScript

`.dsc` files define the build and are the source of truth. `.csproj` and `.sln`
files are generated for IDE support; never edit them. Generate them with
`bxl -vs`, `bxl -vs -cache`, or `bxl -vsall`.

DScript is TypeScript-derived but is not TypeScript:

- Top-level values can only be `const` declarations or functions and are
  therefore immutable. `let` values are allowed inside functions; `var` values
  are disallowed.
- The `qualifier` keyword exposes build parametrization.
- `export` makes values accessible to other specs under the same module;
  `@@public` makes an export visible to other modules.
- Dependencies are declared with `import` or `importFrom`.

DScript path literals are typed:

```typescript
f`path/to/file.cs`       // File
d`path/to/directory`     // Directory
p`path/to/output`        // Output path
a`name`                  // Path atom
r`relative/path`         // Relative path
```

Follow nearby `.dsc` patterns rather than assuming TypeScript syntax. Common
source patterns are:

```typescript
const recursiveSources = globR(d`.`, "*.cs");
const directFiles = [f`First.cs`, f`Second.cs`];
```

When adding a source file, check whether its project uses a glob or an explicit
file list. Add the file to the `.dsc` list when needed. Do not update a generated
project.

Modules use `module.config.bm` or `module.config.dsc`. Module names are globally
unique and normally hierarchical. Respect `allowedDependencies`; add imports
rather than bypassing the module dependency graph.

BuildXL sandbox correctness depends on observing inputs and outputs. Unobserved
file accesses can fail a build or make it uncacheable.

## Building and testing

Run builds from the repository root. On Windows, invoke the batch file through
`cmd /c "..."` and pass `/server-` so agents do not leave a BuildXL server
running:

```powershell
cmd /c "bxl.cmd -minimal /server-"
cmd /c "bxl.cmd Test.BuildXL.Utilities.Collections.dsc /server-"
cmd /c "bxl.cmd Test.BuildXL.Utilities.Collections.dsc -TestClass Test.BuildXL.Utilities.Collections.BitSetTests /server-"
cmd /c "bxl.cmd Test.BuildXL.Utilities.Collections.dsc -TestMethod Test.BuildXL.Utilities.Collections.BitSetTests.RoundToValidBitCount /server-"
cmd /c "bxl.cmd /q:ReleaseNet10 /server-"
```

On Linux, use `./bxl.sh`. Microsoft internal developers need `--internal` for
internal dependencies; external contributors must omit it. The first run may
require `sudo`.

```bash
./bxl.sh --internal --minimal /server-
./bxl.sh --internal --test-class Test.BuildXL.Utilities.Collections.BitSetTests /server-
./bxl.sh --internal --test-method Test.BuildXL.Utilities.Collections.BitSetTests.RoundToValidBitCount /server-
```

The first build may restore the LKG and credential provider, so allow at least
five minutes. Build output ends with `Build Succeeded` or `Build FAILED`. On
failure, use the printed log directory and inspect `BuildXL.err` for the
authoritative errors.

`-TestClass` and `-TestMethod` succeed when they match no tests. Verify the fully
qualified name exists and confirm the expected tests actually ran.

Use the smallest relevant validation first:

```powershell
cmd /c "bxl.cmd <target-test-project>.dsc /server-"
cmd /c "bxl.cmd -minimal /server-"
cmd /c "bxl.cmd /server-"
```

The standard build and test suite is slow. `RunCheckInTests.cmd` performs
multiple configurations and fingerprint checks and is normally left to PR CI.
Use a Release qualifier when validating performance-sensitive changes.

Manually invoked benchmarks should remain `BuildXLSdk.test` projects, with the
entire test run gated by `skipTestRun` and an `Environment.getFlag` build
parameter. This keeps benchmarks compiled but prevents automation from
scheduling them. Run the utilities benchmarks with:

```powershell
cmd /c "bxl.cmd Test.BuildXL.Utilities.Benchmarks.dsc /p:[Sdk.BuildXL]runBenchmarks=1 /q:ReleaseNet10 /server-"
```

### Writing tests

Keep new tests few and focused on behavior the change introduces or fixes:

- Cover changes with both unit and integration tests, keeping a balance
  between them. Use unit tests for targeted low-level validations (an
  algorithm, a parser, a tricky edge case). Rely on integration tests (for
  example, scheduler or end-to-end tests that run a build) to validate the
  high-level glue between components. Do not write a unit test for every minor
  detail or code path; prefer a smaller number of integration tests that
  exercise the change as a whole.
- Group cases that exercise the same logic with different inputs into a single
  theory (`[Theory]` with `[InlineData]`/`[MemberData]`) instead of writing
  near-duplicate `[Fact]` methods.
- Do not add tests for trivial plumbing. For example, when adding a new
  argument or option, do not add a test that only checks it is accepted or
  parsed if other new tests already depend on it working.
- Do not write tests that restate the implementation or only check constants,
  defaults, or trivial accessors.

### Test runs during review iterations

Tests are slow, so do not rerun them after every review tweak:

1. For the initial set of changes, including tests, build and run the relevant
   tests to verify everything works.
2. Then tell the user that you will wait for their review and will not rerun
   tests until they say they are done reviewing or iterating.
3. While iterating on review feedback, apply the requested changes without
   rerunning tests. After each such change, remind the user that tests were not
   rerun.
4. When the user says review is complete, run the relevant tests again before
   considering the work done.

## Code conventions

Follow `.editorconfig` and nearby code. In C#:

- Private instance, static, and thread-static fields use `m_`, `s_`, and `t_`
  prefixes respectively.
- Constants and public members use PascalCase; parameters and locals use
  camelCase.
- Method and test names use PascalCase without underscores.
- Always use braces for control statements.
- Use `var` when the type is apparent from the right-hand side; use an explicit
  type for built-ins or when the type is not obvious.

Every new C# file starts with:

```csharp
// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
```

## Keep changes minimal and easy to review

Every changed line costs reviewer time, so change what the task needs and
nothing else. Minimal does not mean incomplete. Include the tests, `.dsc`
updates, and documentation that the change needs.

- Do not reformat, reorder, rename, or restyle code that the task does not
  need to change. Report unrelated cleanups and pre-existing issues to the
  user instead of fixing them in the same change.
- Preserve each file's line endings, encoding, and byte order mark. The
  repository has both CRLF and LF files, and `.gitattributes` turns off
  line-ending normalization, so converting a file marks every line as changed.
- Prefer the simplest design that solves the task. Do not add configuration
  options, abstractions, or extension points that the task does not need.
- Keep mechanical changes, such as moves, renames, and formatting, in their
  own commit or PR, separate from behavior changes, so reviewers can skim
  them. Move code unchanged, then edit it in a later commit.
- If a task needs a large refactor first, propose it to the user as a
  separate PR.
- Remove debugging code, commented-out code, and temporary files. Do not add
  comments that describe the edit, such as "changed X to Y".

The PR description becomes the squash-merge commit message. State briefly what
changed, why, and how it was validated. Name every behavior change, including
any inside a refactor or move. Update the description when the scope changes
during review.

## Git

- Name branches `dev/[username]/[short-kebab-case-description]`.
- Do not amend, rebase, force-push, or otherwise rewrite history unless the
  user explicitly requests it. Add a new commit instead.
- Do not push unless the user explicitly requests it. Make local commits
  only when instructed by the user.

## Worktrees

Place parallel worktrees under the sibling
`../BuildXL.Internal.worktrees/<feature>` directory. Worktrees share the main
worktree's `Out\Cache`, so builds can reuse cache entries.

On Windows, `bxl.cmd` wraps the build with `RunInSubst.exe`, which serializes
access via `.SubstLock`: start the build normally (`bxl.cmd -minimal /server-`,
with no extra flags) and let it queue behind the worktree currently using the
drive. A queued build may appear hung — that is expected; wait it out or ask the
user, do not "fix" it.

On Windows, never run the `subst` command yourself, for any drive letter, for
any reason. Do not remap, unmap, or create a subst drive; do not pass `-NoSubst`
or any other flag to route around `RunInSubst.exe`; do not modify or delete
`.SubstLock`; do not terminate processes to bypass the queue. This applies even
when a build fails with a path-length, "invalid parameter", or other
subst-looking error — that failure is a signal to stop and ask the user, not to
invent a drive-letter or `-NoSubst` workaround. When diagnosing which worktree
owns the subst mapping, use the absolute path of the running `RunInSubst.exe`,
and report it rather than acting on it.

## Improving these instructions

When the user says a set of changes is ready to merge, or you know a PR has been
sent for it, review whether these team-wide instructions should change:

1. Reread these instructions and any related files under `.github/`.
2. Inspect the user's available Copilot memories.
3. Revisit the interactions for this set of changes, looking for corrections,
   repeated feedback, workarounds, or conventions the user had to explain.
4. Keep only patterns that apply team-wide beyond the current change. Skip
   task-specific details, personal preferences, and anything already covered.

If you find a worthwhile update, briefly describe it and offer to make it in a
separate PR. Do not add it to the current change, and do not edit these
instructions without the user's approval.
