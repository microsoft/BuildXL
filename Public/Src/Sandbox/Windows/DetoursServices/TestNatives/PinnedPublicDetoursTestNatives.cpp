// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"

#include <detours.h>

// Exposes pinned public Detours entry points to the native export-enumeration and cross-width import-writer tests.

/// Forwards module export enumeration and callback/context to the pinned implementation.
extern "C" BOOL WINAPI PinnedPublicDetoursEnumerateExports(
    HMODULE module,
    PVOID context,
    PF_DETOUR_ENUMERATE_EXPORT_CALLBACK callback)
{
    return DetourEnumerateExports(module, context, callback);
}

/// Updates module imports using the supplied classified targetMachine; preserves the underlying BOOL/last-error contract.
extern "C" BOOL WINAPI PinnedPublicDetoursUpdateImportsForMachine(
    HANDLE process,
    HMODULE module,
    WORD targetMachine,
    LPCSTR* dlls,
    DWORD dllCount)
{
    return BuildXLDetourUpdateProcessWithDllEx(
        process, module, targetMachine, dlls, dllCount);
}

/// Exercises the upstream public import-update entry without the explicit target-machine adapter.
extern "C" BOOL WINAPI PinnedPublicDetoursUpdateImportsLegacy(
    HANDLE process,
    HMODULE module,
    LPCSTR* dlls,
    DWORD dllCount)
{
    return DetourUpdateProcessWithDllEx(process, module, FALSE, dlls, dllCount);
}
