// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include "targetver.h"
#include <Windows.h>

#include "DetoursTestApi.h"

/// Validated PE identity and CLR/CHPE evidence consumed by process classification and payload validation.
struct ProcessImageInformation
{
    HMODULE ImageBase = nullptr;
    USHORT Machine = IMAGE_FILE_MACHINE_UNKNOWN;
    WORD OptionalHeaderMagic = 0;
    bool HasChpeMetadata = false;
    bool IsNeutralManagedImage = false;
    bool IsDll = false;
};

/// Reads an image in processHandle at imageBase, using headerRegionSize to bound the initial NT-header lookup.
/// Publishes imageInformation only on success; false leaves a Win32 last-error for malformed metadata, address overflow or a failed read.
BUILDXL_DETOURS_TEST_API
bool TryReadProcessImage(
    HANDLE processHandle,
    HMODULE imageBase,
    SIZE_T headerRegionSize,
    ProcessImageInformation& imageInformation) noexcept;
