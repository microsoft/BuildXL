// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"

#include "ProcessArchitectureDetector.h"
#include "ProcessImageReader.h"

// Collects live process/main-image evidence for DetouredProcessInjectorPolicy before selecting a payload and injection route.

// Remote process addresses require explicit pointer conversions.
#pragma warning(disable: 26490)

namespace
{
    typedef BOOL(WINAPI* IsWow64Process2Function)(
        HANDLE processHandle,
        USHORT* processMachine,
        USHORT* nativeMachine);

    IsWow64Process2Function GetIsWow64Process2() noexcept
    {
        HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
        if (kernel32 == nullptr)
        {
            return nullptr;
        }

#pragma warning(push)
#pragma warning(disable: 4191 26490)
        return reinterpret_cast<IsWow64Process2Function>(
            GetProcAddress(kernel32, "IsWow64Process2"));
#pragma warning(pop)
    }

    bool TryFindMainImage(
        HANDLE processHandle,
        ProcessImageInformation& imageInformation) noexcept
    {
        SYSTEM_INFO systemInformation = {};
        GetSystemInfo(&systemInformation);

        ULONG_PTR address =
            reinterpret_cast<ULONG_PTR>(systemInformation.lpMinimumApplicationAddress);
        const ULONG_PTR maximumAddress =
            reinterpret_cast<ULONG_PTR>(systemInformation.lpMaximumApplicationAddress);

        ProcessImageInformation mainImage = {};
        bool foundMainImage = false;
        DWORD lastReadError = ERROR_SUCCESS;

        while (address < maximumAddress)
        {
            MEMORY_BASIC_INFORMATION memoryInformation = {};
            if (VirtualQueryEx(
                    processHandle,
                    reinterpret_cast<LPCVOID>(address),
                    &memoryInformation,
                    sizeof(memoryInformation)) == 0)
            {
                break;
            }

            const ULONG_PTR regionBase =
                reinterpret_cast<ULONG_PTR>(memoryInformation.BaseAddress);
            if (memoryInformation.RegionSize > MAXULONG_PTR - regionBase)
            {
                break;
            }

            const ULONG_PTR nextAddress = regionBase + memoryInformation.RegionSize;
            if (nextAddress <= address)
            {
                break;
            }

            if (memoryInformation.State == MEM_COMMIT
                && memoryInformation.Type == MEM_IMAGE
                && memoryInformation.BaseAddress == memoryInformation.AllocationBase)
            {
                ProcessImageInformation candidate = {};
                if (TryReadProcessImage(
                        processHandle,
                        static_cast<HMODULE>(memoryInformation.AllocationBase),
                        memoryInformation.RegionSize,
                        candidate))
                {
                    if (!candidate.IsDll)
                    {
                        if (foundMainImage)
                        {
                            SetLastError(ERROR_BAD_EXE_FORMAT);
                            return false;
                        }

                        mainImage = candidate;
                        foundMainImage = true;
                    }
                }
                else
                {
                    lastReadError = GetLastError();
                }
            }

            address = nextAddress;
        }

        if (!foundMainImage)
        {
            SetLastError(
                lastReadError == ERROR_SUCCESS
                    ? ERROR_BAD_EXE_FORMAT
                    : lastReadError);
            return false;
        }

        imageInformation = mainImage;
        return true;
    }

    void QueryWow64Process2Diagnostic(
        HANDLE processHandle,
        ProcessArchitectureResult& result) noexcept
    {
        const IsWow64Process2Function isWow64Process2 = GetIsWow64Process2();
        if (isWow64Process2 == nullptr)
        {
            result.Wow64Process2Error = ERROR_CALL_NOT_IMPLEMENTED;
            return;
        }

        if (!isWow64Process2(
                processHandle,
                &result.Wow64ProcessMachine,
                &result.Wow64NativeMachine))
        {
            result.Wow64Process2Error = GetLastError();
            return;
        }

        result.HasWow64Process2Information = true;
    }
}

ProcessMachineCapabilities GetCurrentProcessMachineCapabilities() noexcept
{
    ProcessMachineCapabilities capabilities = {};
    const HANDLE currentProcess = GetCurrentProcess();

    const IsWow64Process2Function isWow64Process2 = GetIsWow64Process2();
    if (isWow64Process2 != nullptr)
    {
        USHORT processMachine = IMAGE_FILE_MACHINE_UNKNOWN;
        USHORT nativeMachine = IMAGE_FILE_MACHINE_UNKNOWN;
        if (isWow64Process2(
                currentProcess,
                &processMachine,
                &nativeMachine))
        {
            capabilities.NativeMachine = nativeMachine;
        }
    }

    PROCESS_MACHINE_INFORMATION processMachineInformation = {};
    capabilities.SupportsProcessMachineTypeInfo = GetProcessInformation(
        currentProcess,
        ProcessMachineTypeInfo,
        &processMachineInformation,
        sizeof(processMachineInformation)) != FALSE;

    return capabilities;
}

ProcessArchitectureResult GetProcessArchitecture(HANDLE processHandle) noexcept
{
    ProcessArchitectureResult result = {};
    QueryWow64Process2Diagnostic(processHandle, result);

    PROCESS_MACHINE_INFORMATION processMachineInformation = {};
    if (!GetProcessInformation(
            processHandle,
            ProcessMachineTypeInfo,
            &processMachineInformation,
            sizeof(processMachineInformation)))
    {
        result.Status =
            ProcessArchitectureDetectionStatus::ProcessMachineQueryFailed;
        result.Error = GetLastError();
        return result;
    }

    ProcessImageInformation imageInformation = {};
    if (!TryFindMainImage(processHandle, imageInformation))
    {
        result.Status =
            ProcessArchitectureDetectionStatus::MainImageQueryFailed;
        result.Error = GetLastError();
        return result;
    }

    result.ImageBase = imageInformation.ImageBase;
    result.Evidence.ProcessMachine = processMachineInformation.ProcessMachine;
    result.Evidence.MachineAttributes =
        static_cast<DWORD>(processMachineInformation.MachineAttributes);
    result.Evidence.ImageMachine = imageInformation.Machine;
    result.Evidence.HasChpeMetadata = imageInformation.HasChpeMetadata;
    result.Evidence.IsNeutralManagedImage = imageInformation.IsNeutralManagedImage;
    result.Architecture = ClassifyProcessArchitectureEvidence(result.Evidence);

    if (result.Architecture == ProcessArchitecture::Unsupported)
    {
        result.Status =
            ProcessArchitectureDetectionStatus::UnsupportedEvidence;
        result.Error = ERROR_BAD_EXE_FORMAT;
    }
    else
    {
        result.Status = ProcessArchitectureDetectionStatus::Succeeded;
    }

    return result;
}
