// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"
#include "DetouredProcessInjector.h"
#include "ProcessArchitectureTestFixture.h"

// Test-only import replacements exercise the production injector's error propagation without updating real process imports.

namespace
{
    thread_local DWORD s_importUpdateError = ERROR_SUCCESS;
    thread_local ULONG s_importUpdateCalls = 0;

    BOOL FailImportUpdate()
    {
        ++s_importUpdateCalls;
        SetLastError(s_importUpdateError);
        return FALSE;
    }
}

/// Counts an import update attempt and fails with the test's configured Win32 last-error.
extern "C" BOOL WINAPI TestDetourUpdateProcessWithDll(HANDLE, LPCSTR*, DWORD)
{
    return FailImportUpdate();
}

/// Failing replacement for the classified-machine import writer, sharing the same test error/counter.
extern "C" BOOL WINAPI TestBuildXLDetourUpdateProcessWithDllEx(HANDLE, HMODULE, WORD, LPCSTR*, DWORD)
{
    return FailImportUpdate();
}

/// Runs classified or legacy local injection with payloadPath, returning its error and the number of import-writer calls.
extern "C" DWORD WINAPI ExerciseImportUpdateFailure(
    DWORD error,
    BOOL classified,
    LPCSTR payloadPath,
    PULONG updateCalls)
{
    s_importUpdateError = error;
    s_importUpdateCalls = 0;
    GUID payloadGuid = {};
    ProcessMachineCapabilities capabilities = { IMAGE_FILE_MACHINE_ARM64, true };
    DetouredProcessInjector injector(payloadGuid, capabilities);
    injector.Init(INVALID_HANDLE_VALUE, INVALID_HANDLE_VALUE, 0, nullptr, 0, nullptr);
    injector.SetDlls(payloadPath, payloadPath, "arm64.dll");
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;
    const DWORD result = classified != FALSE
        ? injector.InjectProcess(GetCurrentProcess(), GetCurrentProcessId(), false)
        : injector.LocalInjectProcess(GetCurrentProcess(), false);
    *updateCalls = s_importUpdateCalls;
    return result;
}
