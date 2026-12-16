// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include "targetver.h"
#include <Windows.h>

#include "DetoursTestApi.h"

/// Execution identity used to choose Detours payloads and local/broker injection, including x64-compatible ARM64EC.
enum class ProcessArchitecture
{
    Unsupported = 0,
    X86,
    X64,
    Arm64,
    Arm64Ec,
};

/// Windows process-machine and PE-image evidence collected by ProcessArchitectureDetector for classification.
struct ProcessArchitectureEvidence
{
    USHORT ProcessMachine = IMAGE_FILE_MACHINE_UNKNOWN;
    DWORD MachineAttributes = 0;
    USHORT ImageMachine = IMAGE_FILE_MACHINE_UNKNOWN;
    bool HasChpeMetadata = false;
    bool IsNeutralManagedImage = false;
};

/// Reconciles process and image identity, including neutral managed images; inconsistent or unsupported combinations return Unsupported.
BUILDXL_DETOURS_TEST_API
ProcessArchitecture ClassifyProcessArchitectureEvidence(
    const ProcessArchitectureEvidence& evidence) noexcept;
