// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"

#include "ProcessPayloadValidator.h"
#include "UniqueHandle.h"

#include <algorithm>

// Validates configured injection DLLs before process mutation; temporary image mappings are released without loading DLL code.

namespace
{
    /// Owns the validator's read-only image view and unmaps it when validation finishes.
    class MappedView
    {
    public:
        explicit MappedView(PVOID view) noexcept
            : m_view(view)
        {
        }

        ~MappedView()
        {
            if (m_view != nullptr)
            {
                UnmapViewOfFile(m_view);
            }
        }

        PVOID Get() const noexcept
        {
            return m_view;
        }

        MappedView(const MappedView&) = delete;
        MappedView& operator=(const MappedView&) = delete;
        MappedView(MappedView&&) = delete;
        MappedView& operator=(MappedView&&) = delete;

    private:
        MappedView() = delete;
        PVOID m_view;
    };

    constexpr ProcessPayloadValidationResult Failure(
        ProcessPayloadValidationStatus status,
        DWORD error) noexcept
    {
        ProcessPayloadValidationResult result = {};
        result.Status = status;
        result.Error = error;
        return result;
    }

    constexpr bool IsMissingPathError(DWORD error) noexcept
    {
        return error == ERROR_FILE_NOT_FOUND
            || error == ERROR_PATH_NOT_FOUND;
    }
}

bool IsProcessPayloadIdentityCompatible(
    const ProcessImageInformation& image,
    ProcessArchitecture expectedArchitecture) noexcept
{
    if (!image.IsDll)
    {
        return false;
    }

    switch (expectedArchitecture)
    {
    case ProcessArchitecture::X86:
        return image.Machine == IMAGE_FILE_MACHINE_I386
            && image.OptionalHeaderMagic == IMAGE_NT_OPTIONAL_HDR32_MAGIC;
    case ProcessArchitecture::X64:
    case ProcessArchitecture::Arm64Ec:
        return image.Machine == IMAGE_FILE_MACHINE_AMD64
            && image.OptionalHeaderMagic == IMAGE_NT_OPTIONAL_HDR64_MAGIC
            && !image.HasChpeMetadata;
    case ProcessArchitecture::Arm64:
        return image.Machine == IMAGE_FILE_MACHINE_ARM64
            && image.OptionalHeaderMagic == IMAGE_NT_OPTIONAL_HDR64_MAGIC
            && !image.HasChpeMetadata;
    case ProcessArchitecture::Unsupported:
        return false;
    }

    return false;
}

ProcessPayloadValidationResult ValidateProcessPayload(
    LPCWSTR path,
    ProcessArchitecture expectedArchitecture)
{
    if (path == nullptr || *path == L'\0')
    {
        return Failure(
            ProcessPayloadValidationStatus::PathMissing,
            ERROR_MOD_NOT_FOUND);
    }

    unique_handle<> file(
        CreateFileW(
            path,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_DELETE,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr));
    if (file.get() == INVALID_HANDLE_VALUE)
    {
        const DWORD error = GetLastError();
        return Failure(
            IsMissingPathError(error)
                ? ProcessPayloadValidationStatus::PathMissing
                : ProcessPayloadValidationStatus::OpenFailed,
            IsMissingPathError(error) ? ERROR_MOD_NOT_FOUND : error);
    }

    unique_handle<nullptr> mapping(
        CreateFileMappingW(
            file.get(),
            nullptr,
            PAGE_READONLY | SEC_IMAGE_NO_EXECUTE,
            0,
            0,
            nullptr));
    if (mapping.get() == nullptr)
    {
        return Failure(
            ProcessPayloadValidationStatus::MappingFailed,
            GetLastError());
    }

    MappedView view(MapViewOfFile(
        mapping.get(),
        FILE_MAP_READ,
        0,
        0,
        0));
    if (view.Get() == nullptr)
    {
        return Failure(
            ProcessPayloadValidationStatus::MappingFailed,
            GetLastError());
    }

    MEMORY_BASIC_INFORMATION memoryInformation = {};
    if (VirtualQuery(
            view.Get(),
            &memoryInformation,
            sizeof(memoryInformation)) == 0)
    {
        return Failure(
            ProcessPayloadValidationStatus::MappingFailed,
            GetLastError());
    }

    ProcessImageInformation image = {};
    if (!TryReadProcessImage(
            GetCurrentProcess(),
            static_cast<HMODULE>(view.Get()),
            memoryInformation.RegionSize,
            image))
    {
        return Failure(
            ProcessPayloadValidationStatus::ImageReadFailed,
            GetLastError());
    }

    image.ImageBase = nullptr;

    if (!IsProcessPayloadIdentityCompatible(image, expectedArchitecture))
    {
        ProcessPayloadValidationResult result = Failure(
            ProcessPayloadValidationStatus::IdentityMismatch,
            ERROR_BAD_EXE_FORMAT);
        result.Image = image;
        return result;
    }

    ProcessPayloadValidationResult result = {};
    result.Status = ProcessPayloadValidationStatus::Succeeded;
    result.Image = image;
    return result;
}

ProcessPayloadValidationResult ValidateProcessPayload(
    LPCSTR path,
    ProcessArchitecture expectedArchitecture)
{
    if (path == nullptr || *path == '\0')
    {
        return Failure(
            ProcessPayloadValidationStatus::PathMissing,
            ERROR_MOD_NOT_FOUND);
    }

    const std::string asciiPath(path);
    if (!std::all_of(
            asciiPath.cbegin(),
            asciiPath.cend(),
            [](unsigned char value) noexcept
            {
                return value <= 0x7f;
            }))
    {
        return Failure(
            ProcessPayloadValidationStatus::PathConversionFailed,
            ERROR_NO_UNICODE_TRANSLATION);
    }

    const std::wstring widePath(
        asciiPath.cbegin(),
        asciiPath.cend());
    return ValidateProcessPayload(
        widePath.c_str(),
        expectedArchitecture);
}
