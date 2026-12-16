// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"

#include "ProcessArchitecture.h"

// Matching process and image machines give X86, X64 (Arm64Ec when the image has CHPE metadata) or Arm64.
// An AnyCPU managed image (x86 PE header, no CHPE) inside an x64 or ARM64 process takes the process architecture.
// Every other combination is Unsupported.

ProcessArchitecture ClassifyProcessArchitectureEvidence(
    const ProcessArchitectureEvidence& evidence) noexcept
{
    if (evidence.ProcessMachine == IMAGE_FILE_MACHINE_I386
        && evidence.ImageMachine == IMAGE_FILE_MACHINE_I386)
    {
        return ProcessArchitecture::X86;
    }

    if (evidence.ProcessMachine == IMAGE_FILE_MACHINE_AMD64
        && evidence.ImageMachine == IMAGE_FILE_MACHINE_AMD64)
    {
        return evidence.HasChpeMetadata
            ? ProcessArchitecture::Arm64Ec
            : ProcessArchitecture::X64;
    }

    if (evidence.ProcessMachine == IMAGE_FILE_MACHINE_ARM64
        && evidence.ImageMachine == IMAGE_FILE_MACHINE_ARM64)
    {
        return ProcessArchitecture::Arm64;
    }

    if ((evidence.ProcessMachine == IMAGE_FILE_MACHINE_AMD64
            || evidence.ProcessMachine == IMAGE_FILE_MACHINE_ARM64)
        && evidence.ImageMachine == IMAGE_FILE_MACHINE_I386
        && evidence.IsNeutralManagedImage
        && !evidence.HasChpeMetadata)
    {
        return evidence.ProcessMachine == IMAGE_FILE_MACHINE_ARM64
            ? ProcessArchitecture::Arm64
            : ProcessArchitecture::X64;
    }

    return ProcessArchitecture::Unsupported;
}
