// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"
#include "ProcessImageReader.h"
#include "UniqueHandle.h"
#include <array>
#include <cstdio>
#include <cwchar>

// Native ARM64 child used by Arm64DetoursTest to observe payload identity and file-access policy during CRT initialization.

namespace
{
    bool g_mainEntered = false;

    bool ReadImage(HMODULE module, ProcessImageInformation& image) noexcept
    {
        MEMORY_BASIC_INFORMATION region = {};
        if (module == nullptr
            || VirtualQuery(module, &region, sizeof(region)) != sizeof(region)
            || region.BaseAddress != module
            || region.Type != MEM_IMAGE)
        {
            return false;
        }

        return TryReadProcessImage(GetCurrentProcess(), module, region.RegionSize, image);
    }

    struct InitializationObservation
    {
        ProcessImageInformation Child = {};
        ProcessImageInformation Payload = {};
        bool ChildImageRead = false;
        bool PayloadImageRead = false;
        bool PayloadPresent = false;
        bool OrdinalOnePresent = false;
        bool BeforeMain = false;
        DWORD ReadError = ERROR_INVALID_DATA;
        bool WriteBeforeMain = false;
        DWORD WriteError = ERROR_INVALID_DATA;
        std::array<WCHAR, 32768> PayloadPath = {};

        InitializationObservation() noexcept
        {
            ChildImageRead = ReadImage(GetModuleHandleW(nullptr), Child);
            HMODULE payload = GetModuleHandleW(L"DetoursServices2.dll");
            PayloadPresent = payload != nullptr;
            if (PayloadPresent)
            {
                PayloadImageRead = ReadImage(payload, Payload);
                OrdinalOnePresent = GetProcAddress(payload, MAKEINTRESOURCEA(1)) != nullptr;
                const DWORD length = GetModuleFileNameW(payload, PayloadPath.data(), 32768);
                if (length == 0 || length >= PayloadPath.size())
                {
                    PayloadImageRead = false;
                }
            }

            std::array<WCHAR, MAX_PATH> input = {};
            const DWORD length = GetEnvironmentVariableW(L"BUILDXL_ARM64_PROBE_INPUT", input.data(), MAX_PATH);
            if (length == 0 || length >= input.size())
            {
                return;
            }

            BeforeMain = !g_mainEntered;
            const HANDLE openedFile = CreateFileW(
                input.data(),
                GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                nullptr,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                nullptr);
            ReadError = openedFile == INVALID_HANDLE_VALUE ? GetLastError() : ERROR_SUCCESS;
            const unique_handle file(openedFile);

            std::array<WCHAR, MAX_PATH> output = {};
            const DWORD outputLength = GetEnvironmentVariableW(L"BUILDXL_ARM64_PROBE_OUTPUT", output.data(), MAX_PATH);
            if (outputLength == 0 || outputLength >= output.size())
            {
                return;
            }

            WriteBeforeMain = !g_mainEntered;
            const HANDLE openedOutput = CreateFileW(
                output.data(),
                GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                nullptr,
                CREATE_ALWAYS,
                FILE_ATTRIBUTE_NORMAL,
                nullptr);
            WriteError = openedOutput == INVALID_HANDLE_VALUE ? GetLastError() : ERROR_SUCCESS;
            const unique_handle outputFile(openedOutput);
            if (WriteError != ERROR_SUCCESS)
            {
                return;
            }

            constexpr char content[] = "ARM64 pre-main output";
            static_assert(sizeof(content) - 1 <= MAXDWORD);
            constexpr DWORD contentLength = sizeof(content) - 1;
            DWORD bytesWritten = 0;
            if (!WriteFile(outputFile.get(), &content[0], contentLength, &bytesWritten, nullptr))
            {
                WriteError = GetLastError();
                return;
            }

            WriteError = bytesWritten == contentLength ? DWORD{ERROR_SUCCESS} : DWORD{ERROR_WRITE_FAULT};
        }
    };

    // This observation must happen in CRT initialization, not in main.
    const InitializationObservation g_initialization;
}

#pragma warning(push)
// CRT argv is accessed only after checking argc and the pointer.
#pragma warning(disable: 26461 26481)
/// Rejects bad arguments with ERROR_INVALID_PARAMETER; otherwise prints the pre-main observations.
/// Returns ERROR_BAD_EXE_FORMAT for invalid child/payload images, ERROR_MOD_NOT_FOUND for a missing payload, or ERROR_PROC_NOT_FOUND for missing ordinal 1.
/// Returns ERROR_INVALID_DATA if pre-main execution or the allow/deny read check fails.
int wmain(int argc, wchar_t** argv)
{
    g_mainEntered = true;
    const bool allowRead = argc == 2
        && argv != nullptr
        && std::wcscmp(argv[1], L"allow-read") == 0;
    if (argc != 1 && !allowRead)
    {
        return ERROR_INVALID_PARAMETER;
    }

    const auto& observation = g_initialization;
    wprintf(
        L"child-machine=%04X\npayload-machine=%04X\nchild-chpe=%d\npayload-chpe=%d\n"
        L"ordinal-one=%d\nbefore-main=%d\nread-error=%lu\npayload-path=%ls\n"
        L"write-before-main=%d\nwrite-error=%lu\n",
        static_cast<unsigned int>(observation.Child.Machine),
        static_cast<unsigned int>(observation.Payload.Machine),
        observation.Child.HasChpeMetadata ? 1 : 0,
        observation.Payload.HasChpeMetadata ? 1 : 0,
        observation.OrdinalOnePresent ? 1 : 0,
        observation.BeforeMain ? 1 : 0,
        observation.ReadError,
        observation.PayloadPath.data(),
        observation.WriteBeforeMain ? 1 : 0,
        observation.WriteError);

    if (!observation.ChildImageRead
        || observation.Child.Machine != IMAGE_FILE_MACHINE_ARM64
        || observation.Child.OptionalHeaderMagic != IMAGE_NT_OPTIONAL_HDR64_MAGIC
        || observation.Child.HasChpeMetadata
        || observation.Child.IsDll)
    {
        return ERROR_BAD_EXE_FORMAT;
    }

    if (!observation.PayloadPresent)
    {
        return ERROR_MOD_NOT_FOUND;
    }

    if (!observation.PayloadImageRead
        || observation.Payload.Machine != IMAGE_FILE_MACHINE_ARM64
        || observation.Payload.OptionalHeaderMagic != IMAGE_NT_OPTIONAL_HDR64_MAGIC
        || observation.Payload.HasChpeMetadata
        || !observation.Payload.IsDll)
    {
        return ERROR_BAD_EXE_FORMAT;
    }

    if (!observation.OrdinalOnePresent)
    {
        return ERROR_PROC_NOT_FOUND;
    }

    const DWORD expectedReadError = allowRead ? DWORD{ERROR_SUCCESS} : DWORD{ERROR_ACCESS_DENIED};
    if (!observation.BeforeMain || observation.ReadError != expectedReadError)
    {
        return ERROR_INVALID_DATA;
    }

    return ERROR_SUCCESS;
}
#pragma warning(pop)
