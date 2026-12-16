// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"

#include "ProcessImageReader.h"

// Reads PE/CLR/CHPE metadata without executing the image.

// Windows PE and remote-memory APIs require explicit conversions between fixed-width fields,
// pointer-sized addresses, and typed pointers.
#pragma warning(disable: 26472 26490)

namespace
{
    bool ReadProcessMemoryExact(
        HANDLE processHandle,
        ULONG_PTR remoteAddress,
        void* destination,
        SIZE_T size) noexcept
    {
        SIZE_T bytesRead = 0;
        if (!ReadProcessMemory(
                processHandle,
                reinterpret_cast<LPCVOID>(remoteAddress),
                destination,
                size,
                &bytesRead))
        {
            return false;
        }

        if (bytesRead != size)
        {
            SetLastError(ERROR_PARTIAL_COPY);
            return false;
        }

        return true;
    }

    bool TryAddOffset(
        ULONG_PTR baseAddress,
        SIZE_T offset,
        ULONG_PTR& result) noexcept
    {
        if (offset > MAXULONG_PTR - baseAddress)
        {
            SetLastError(ERROR_ARITHMETIC_OVERFLOW);
            return false;
        }

        result = baseAddress + offset;
        return true;
    }

    bool TryReadChpeMetadata(
        HANDLE processHandle,
        ULONG_PTR imageBase,
        DWORD sizeOfImage,
        const IMAGE_DATA_DIRECTORY& loadConfigDirectory,
        bool& hasChpeMetadata) noexcept
    {
        hasChpeMetadata = false;

        if (loadConfigDirectory.VirtualAddress == 0 && loadConfigDirectory.Size == 0)
        {
            return true;
        }

        if (loadConfigDirectory.VirtualAddress == 0 || loadConfigDirectory.Size == 0)
        {
            SetLastError(ERROR_BAD_EXE_FORMAT);
            return false;
        }

        constexpr SIZE_T chpeMetadataEnd =
            FIELD_OFFSET(IMAGE_LOAD_CONFIG_DIRECTORY64, CHPEMetadataPointer)
            + sizeof(ULONGLONG);

        if (loadConfigDirectory.Size < chpeMetadataEnd)
        {
            return true;
        }

        if (loadConfigDirectory.VirtualAddress > sizeOfImage
            || chpeMetadataEnd > sizeOfImage - loadConfigDirectory.VirtualAddress)
        {
            SetLastError(ERROR_BAD_EXE_FORMAT);
            return false;
        }

        ULONG_PTR loadConfigAddress = 0;
        if (!TryAddOffset(imageBase, loadConfigDirectory.VirtualAddress, loadConfigAddress))
        {
            return false;
        }

        DWORD loadConfigSize = 0;
        if (!ReadProcessMemoryExact(
                processHandle,
                loadConfigAddress,
                &loadConfigSize,
                sizeof(loadConfigSize)))
        {
            return false;
        }

        if (loadConfigSize < chpeMetadataEnd)
        {
            return true;
        }

        ULONG_PTR chpeMetadataAddress = 0;
        if (!TryAddOffset(
                loadConfigAddress,
                FIELD_OFFSET(IMAGE_LOAD_CONFIG_DIRECTORY64, CHPEMetadataPointer),
                chpeMetadataAddress))
        {
            return false;
        }

        ULONGLONG chpeMetadataPointer = 0;
        if (!ReadProcessMemoryExact(
                processHandle,
                chpeMetadataAddress,
                &chpeMetadataPointer,
                sizeof(chpeMetadataPointer)))
        {
            return false;
        }

        hasChpeMetadata = chpeMetadataPointer != 0;
        return true;
    }

    bool TryReadNeutralManagedImage(
        HANDLE processHandle,
        ULONG_PTR imageBase,
        DWORD sizeOfImage,
        const IMAGE_DATA_DIRECTORY& clrDirectory,
        bool& isNeutralManagedImage) noexcept
    {
        isNeutralManagedImage = false;
        if (clrDirectory.VirtualAddress == 0 && clrDirectory.Size == 0)
        {
            return true;
        }

        if (clrDirectory.VirtualAddress == 0
            || clrDirectory.Size < sizeof(IMAGE_COR20_HEADER)
            || clrDirectory.VirtualAddress > sizeOfImage
            || clrDirectory.Size > sizeOfImage - clrDirectory.VirtualAddress)
        {
            SetLastError(ERROR_BAD_EXE_FORMAT);
            return false;
        }

        ULONG_PTR clrAddress = 0;
        if (!TryAddOffset(imageBase, clrDirectory.VirtualAddress, clrAddress))
        {
            return false;
        }

        IMAGE_COR20_HEADER clrHeader = {};
        if (!ReadProcessMemoryExact(
                processHandle,
                clrAddress,
                &clrHeader,
                sizeof(clrHeader)))
        {
            return false;
        }

        if (clrHeader.cb < sizeof(clrHeader) || clrHeader.cb > clrDirectory.Size)
        {
            SetLastError(ERROR_BAD_EXE_FORMAT);
            return false;
        }

        isNeutralManagedImage = (clrHeader.Flags & COMIMAGE_FLAGS_ILONLY) != 0
            && (clrHeader.Flags & COMIMAGE_FLAGS_32BITREQUIRED) == 0;
        return true;
    }

    bool AreImageHeaderSizesValid(
        LONG ntHeaderOffset,
        const IMAGE_FILE_HEADER& fileHeader,
        DWORD sizeOfHeaders,
        DWORD sizeOfImage) noexcept
    {
        if (sizeOfHeaders == 0
            || sizeOfImage == 0
            || sizeOfHeaders > sizeOfImage)
        {
            return false;
        }

        const SIZE_T sizeOfHeadersValue{sizeOfHeaders};
        const SIZE_T ntHeaderSize =
            static_cast<SIZE_T>(
                FIELD_OFFSET(IMAGE_NT_HEADERS64, OptionalHeader))
            + fileHeader.SizeOfOptionalHeader;
        const SIZE_T ntHeaderOffsetValue =
            static_cast<SIZE_T>(ntHeaderOffset);

        return ntHeaderOffsetValue <= sizeOfHeadersValue
            && ntHeaderSize <= sizeOfHeadersValue - ntHeaderOffsetValue;
    }
}

bool TryReadProcessImage(
    HANDLE processHandle,
    HMODULE imageBase,
    SIZE_T headerRegionSize,
    ProcessImageInformation& imageInformation) noexcept
{
    const ULONG_PTR imageBaseAddress = reinterpret_cast<ULONG_PTR>(imageBase);

    IMAGE_DOS_HEADER dosHeader = {};
    if (!ReadProcessMemoryExact(
            processHandle,
            imageBaseAddress,
            &dosHeader,
            sizeof(dosHeader)))
    {
        return false;
    }

    if (dosHeader.e_magic != IMAGE_DOS_SIGNATURE
        || dosHeader.e_lfanew < static_cast<LONG>(sizeof(dosHeader)))
    {
        SetLastError(ERROR_BAD_EXE_FORMAT);
        return false;
    }

    constexpr SIZE_T minimumNtHeaderSize =
        FIELD_OFFSET(IMAGE_NT_HEADERS64, OptionalHeader)
        + sizeof(WORD);
    const SIZE_T ntHeaderOffsetValue =
        static_cast<SIZE_T>(dosHeader.e_lfanew);
    if (headerRegionSize < minimumNtHeaderSize
        || ntHeaderOffsetValue > headerRegionSize - minimumNtHeaderSize)
    {
        SetLastError(ERROR_BAD_EXE_FORMAT);
        return false;
    }

    ULONG_PTR ntHeaderAddress = 0;
    if (!TryAddOffset(
            imageBaseAddress,
            static_cast<SIZE_T>(dosHeader.e_lfanew),
            ntHeaderAddress))
    {
        return false;
    }

    DWORD signature = 0;
    if (!ReadProcessMemoryExact(
            processHandle,
            ntHeaderAddress,
            &signature,
            sizeof(signature)))
    {
        return false;
    }

    if (signature != IMAGE_NT_SIGNATURE)
    {
        SetLastError(ERROR_BAD_EXE_FORMAT);
        return false;
    }

    IMAGE_FILE_HEADER fileHeader = {};
    ULONG_PTR fileHeaderAddress = 0;
    if (!TryAddOffset(ntHeaderAddress, sizeof(signature), fileHeaderAddress)
        || !ReadProcessMemoryExact(
            processHandle,
            fileHeaderAddress,
            &fileHeader,
            sizeof(fileHeader)))
    {
        return false;
    }

    if ((fileHeader.Characteristics & IMAGE_FILE_EXECUTABLE_IMAGE) == 0
        || fileHeader.NumberOfSections == 0)
    {
        SetLastError(ERROR_BAD_EXE_FORMAT);
        return false;
    }

    WORD optionalHeaderMagic = 0;
    ULONG_PTR optionalHeaderAddress = 0;
    if (!TryAddOffset(
            ntHeaderAddress,
            FIELD_OFFSET(IMAGE_NT_HEADERS64, OptionalHeader),
            optionalHeaderAddress)
        || !ReadProcessMemoryExact(
            processHandle,
            optionalHeaderAddress,
            &optionalHeaderMagic,
            sizeof(optionalHeaderMagic)))
    {
        return false;
    }

    bool hasChpeMetadata = false;
    bool isNeutralManagedImage = false;
    if (optionalHeaderMagic == IMAGE_NT_OPTIONAL_HDR32_MAGIC)
    {
        if (fileHeader.SizeOfOptionalHeader < sizeof(IMAGE_OPTIONAL_HEADER32))
        {
            SetLastError(ERROR_BAD_EXE_FORMAT);
            return false;
        }

        IMAGE_OPTIONAL_HEADER32 optionalHeader = {};
        if (!ReadProcessMemoryExact(
                processHandle,
                optionalHeaderAddress,
                &optionalHeader,
                sizeof(optionalHeader)))
        {
            return false;
        }

        if (!AreImageHeaderSizesValid(
                dosHeader.e_lfanew,
                fileHeader,
                optionalHeader.SizeOfHeaders,
                optionalHeader.SizeOfImage))
        {
            SetLastError(ERROR_BAD_EXE_FORMAT);
            return false;
        }

        if (fileHeader.Machine == IMAGE_FILE_MACHINE_I386
            && optionalHeader.NumberOfRvaAndSizes > IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR
            && !TryReadNeutralManagedImage(
                processHandle,
                imageBaseAddress,
                optionalHeader.SizeOfImage,
                optionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR],
                isNeutralManagedImage))
        {
            return false;
        }
    }
    else if (optionalHeaderMagic == IMAGE_NT_OPTIONAL_HDR64_MAGIC)
    {
        if (fileHeader.SizeOfOptionalHeader < sizeof(IMAGE_OPTIONAL_HEADER64))
        {
            SetLastError(ERROR_BAD_EXE_FORMAT);
            return false;
        }

        IMAGE_OPTIONAL_HEADER64 optionalHeader = {};
        if (!ReadProcessMemoryExact(
                processHandle,
                optionalHeaderAddress,
                &optionalHeader,
                sizeof(optionalHeader)))
        {
            return false;
        }

        if (!AreImageHeaderSizesValid(
                dosHeader.e_lfanew,
                fileHeader,
                optionalHeader.SizeOfHeaders,
                optionalHeader.SizeOfImage))
        {
            SetLastError(ERROR_BAD_EXE_FORMAT);
            return false;
        }

        if (optionalHeader.NumberOfRvaAndSizes > IMAGE_DIRECTORY_ENTRY_LOAD_CONFIG
            && !TryReadChpeMetadata(
                processHandle,
                imageBaseAddress,
                optionalHeader.SizeOfImage,
                optionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_LOAD_CONFIG],
                hasChpeMetadata))
        {
            return false;
        }
    }
    else
    {
        SetLastError(ERROR_BAD_EXE_FORMAT);
        return false;
    }

    imageInformation.ImageBase = imageBase;
    imageInformation.Machine = fileHeader.Machine;
    imageInformation.OptionalHeaderMagic = optionalHeaderMagic;
    imageInformation.HasChpeMetadata = hasChpeMetadata;
    imageInformation.IsNeutralManagedImage = isNeutralManagedImage;
    imageInformation.IsDll = (fileHeader.Characteristics & IMAGE_FILE_DLL) != 0;
    return true;
}
