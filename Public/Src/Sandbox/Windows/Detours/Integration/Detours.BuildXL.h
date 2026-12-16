// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <Windows.h>

// BuildXL-owned adapter entry points shared by the native bridge/payload; upstream Detours public signatures remain unchanged.

#ifdef __cplusplus
extern "C" {
#endif

/// Registers the shared trace handle (borrowed, not unregistered by BuildXLDetourTraceRelease) and emits a startup trace.
void WINAPI DetourInit();

/// Caches the first registration result, borrowing an existing handle rather than owning it; preserves GetLastError.
ULONG WINAPI BuildXLDetourTraceInitialize();
/// Releases only registration owned by this adapter; users must quiesce first, and the return value is an ETW error code.
ULONG WINAPI BuildXLDetourTraceRelease();

/// Queries provider enablement for level without changing GetLastError.
BOOL WINAPI BuildXLDetourTraceEnabled(UCHAR level);
/// Writes a Unicode message at level when enabled, returning the ETW error code without changing GetLastError.
ULONG WINAPI BuildXLDetourTraceMessage(UCHAR level, PCWSTR message);

/// BuildXL-specific import-update entry; leaves upstream DetourUpdateProcessWithDllEx unchanged.
/// Uses classified targetMachine instead of upstream bIs32BitProcess; unsupported machines return FALSE/ERROR_NOT_SUPPORTED.
BOOL WINAPI BuildXLDetourUpdateProcessWithDllEx(
    HANDLE processHandle,
    HMODULE imageBase,
    WORD targetMachine,
    LPCSTR* dlls,
    DWORD dllCount);

#ifdef __cplusplus
}
#endif
