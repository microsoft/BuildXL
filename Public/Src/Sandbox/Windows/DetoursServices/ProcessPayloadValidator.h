// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include "ProcessArchitecture.h"
#include "ProcessImageReader.h"

#include "DetoursTestApi.h"

/// Payload validation outcome: uninitialized, succeeded or the stage at which validation failed.
enum class ProcessPayloadValidationStatus
{
    Uninitialized = 0,
    Succeeded,
    PathMissing,
    OpenFailed,
    MappingFailed,
    ImageReadFailed,
    IdentityMismatch,
    PathConversionFailed,
};

/// Payload identity and Win32 failure detail consumed by injection policy and diagnostics; ImageBase is not retained after unmapping.
struct ProcessPayloadValidationResult
{
    ProcessPayloadValidationStatus Status =
        ProcessPayloadValidationStatus::Uninitialized;
    ProcessImageInformation Image;
    DWORD Error = ERROR_SUCCESS;
};

/// Requires a DLL with matching PE width/machine; ARM64EC uses the ordinary x64 payload, not a CHPE payload.
BUILDXL_DETOURS_TEST_API
bool IsProcessPayloadIdentityCompatible(
    const ProcessImageInformation& image,
    ProcessArchitecture expectedArchitecture) noexcept;

/// Maps a DLL without executing it and validates its identity; Status/Error distinguish path, mapping, image and identity failures.
BUILDXL_DETOURS_TEST_API
ProcessPayloadValidationResult ValidateProcessPayload(
    LPCWSTR path,
    ProcessArchitecture expectedArchitecture);

/// Validates an ASCII Detours DLL path through the wide-path overload; non-ASCII paths return PathConversionFailed.
BUILDXL_DETOURS_TEST_API
ProcessPayloadValidationResult ValidateProcessPayload(
    LPCSTR path,
    ProcessArchitecture expectedArchitecture);
