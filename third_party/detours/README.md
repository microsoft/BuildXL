# Microsoft Detours (vendored)

This directory contains <https://github.com/microsoft/Detours> at commit
`8ec477064c39a260fb6d9916c3e602168e63c0a4`, with the BuildXL patch
`Public\Src\Sandbox\Windows\Detours\PinnedPublic\cross-width-imports.patch` applied on top.
Builds compile this checked-in tree directly; the patch is kept only to reproduce it when
updating the pin. Keep other BuildXL-specific changes outside this tree.

```text
Name: Microsoft Detours
URL: https://github.com/microsoft/Detours
Version: N/A
Revision: 8ec477064c39a260fb6d9916c3e602168e63c0a4
Update Mechanism: Manual
License: MIT
License File: LICENSE.md
Local Modifications: cross-width-imports.patch (see above)
```

## Updating the pin

1. Download `https://github.com/microsoft/Detours/archive/<new-commit>.zip` and extract it to a
   fresh directory. `$snapshot` below is the extracted `Detours-<new-commit>` folder.
2. Commit the pristine tree so the patch can be regenerated:
   `git -C "$snapshot" init --quiet; git -C "$snapshot" add -A; git -C "$snapshot" commit --quiet -m pristine`
3. Apply the patch (commands below). If it does not apply, port the change by hand in
   `$snapshot\src\creatwth.cpp`, then regenerate the patch body with
   `git -C "$snapshot" diff --output=<temp file>` and replace everything from the first
   `diff --git` line onward in the patch file, keeping its header text.
4. Replace `src` and `LICENSE.md` here with `$snapshot`'s. Keep the directory name and the
   `ThirdParty_detours` path in `config.dsc`.
5. Replace the old commit hash with the new one in this README (opening line and `Revision:`),
   in the patch header, and in `cg\git\cgmanifest.json`. If upstream added or removed files,
   update the `sources` list in `Public\Src\Sandbox\Windows\Detours\PinnedPublic\Detours.dsc`.
6. On a fresh extraction of the new commit, run the drift checks below. They must exit zero.
7. Validate with both Detours implementations (legacy and WinDetours2).

### Reproduction and drift checks

Extract the pristine archive into a fresh disposable directory, never this checked-in drop.
From the BuildXL root:

```powershell
$snapshot = '<extracted pristine upstream root>'
$drop = (Resolve-Path '.\third_party\detours').Path
$patch = (Resolve-Path '.\Public\Src\Sandbox\Windows\Detours\PinnedPublic\cross-width-imports.patch').Path
```

Each command below must exit zero; stop on any failure:

```powershell
git -C "$snapshot" init --quiet
git -C "$snapshot" apply --check --whitespace=error-all "$patch"
git -C "$snapshot" apply --whitespace=error-all "$patch"
git diff --no-index --ignore-cr-at-eol -- "$snapshot\src" "$drop\src"
git diff --no-index --ignore-cr-at-eol -- "$snapshot\LICENSE.md" "$drop\LICENSE.md"
```

Only CR-at-EOL is ignored because the checked-in drop uses Windows line endings. Keep the patch
file LF so it applies exactly to the pristine upstream archive.
