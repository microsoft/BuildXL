// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include "ProcessArchitecture.h"

#include "DetoursTestApi.h"

/// Outcome of collecting the Windows process and main-image evidence used by the injector.
enum class ProcessArchitectureDetectionStatus
{
    Uninitialized = 0,
    Succeeded,
    ProcessMachineQueryFailed,
    MainImageQueryFailed,
    UnsupportedEvidence,
};

/// Host-machine information and API availability used to enable architecture-aware injection.
struct ProcessMachineCapabilities
{
    USHORT NativeMachine = IMAGE_FILE_MACHINE_UNKNOWN;
    bool SupportsProcessMachineTypeInfo = false;
};

/// Classification, main-image address and error evidence returned to injection planning and diagnostics.
struct ProcessArchitectureResult
{
    ProcessArchitectureDetectionStatus Status =
        ProcessArchitectureDetectionStatus::Uninitialized;
    ProcessArchitecture Architecture = ProcessArchitecture::Unsupported;
    HMODULE ImageBase = nullptr;
    ProcessArchitectureEvidence Evidence;
    DWORD Error = ERROR_SUCCESS;

    // IsWow64Process2 is diagnostic only and does not participate in classification.
    bool HasWow64Process2Information = false;
    USHORT Wow64ProcessMachine = IMAGE_FILE_MACHINE_UNKNOWN;
    USHORT Wow64NativeMachine = IMAGE_FILE_MACHINE_UNKNOWN;
    DWORD Wow64Process2Error = ERROR_SUCCESS;
};

/// Probes the current host machine and ProcessMachineTypeInfo support; unavailable information retains its default value.
BUILDXL_DETOURS_TEST_API
ProcessMachineCapabilities GetCurrentProcessMachineCapabilities() noexcept;

/// Classifies a process using ProcessMachineTypeInfo and its unique non-DLL image; Status/Error explain query or evidence failures.
/// IsWow64Process2 fields are diagnostic only, not a substitute for either classification input.
BUILDXL_DETOURS_TEST_API
ProcessArchitectureResult GetProcessArchitecture(HANDLE processHandle) noexcept;
