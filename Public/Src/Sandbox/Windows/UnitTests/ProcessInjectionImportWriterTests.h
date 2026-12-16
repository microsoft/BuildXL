// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <ProcessImageReader.h>

#include "SuspendedProcessTestFixture.h"

#include <array>
#include <cstring>
#include <memory>
#include <string>
#include <type_traits>
#include <vector>

extern "C" __declspec(dllimport) BOOL WINAPI PinnedPublicDetoursUpdateImportsForMachine(
    HANDLE process,
    HMODULE module,
    WORD targetMachine,
    LPCSTR* dlls,
    DWORD dllCount);

extern "C" __declspec(dllimport) BOOL WINAPI PinnedPublicDetoursUpdateImportsLegacy(
    HANDLE process,
    HMODULE module,
    LPCSTR* dlls,
    DWORD dllCount);

extern "C" DWORD WINAPI ExerciseImportUpdateFailure(DWORD, BOOL, LPCSTR, PULONG);

BOOST_AUTO_TEST_SUITE(ProcessInjectionImportWriterTests)

BOOST_AUTO_TEST_CASE(PromotesNeutralManagedImageForExplicitTargetMachine)
{
    constexpr DWORD imageSize = 8192;
    constexpr DWORD clrRva = 4096;
    struct TestCase
    {
        PCSTR Name;
        WORD TargetMachine;
        WORD ExpectedMachine;
        WORD ExpectedMagic;
        bool UseLegacyEntry = false;
        bool ExpectedUpdate = true;
    };

    const TestCase testCases[] = {
        {"AMD64", IMAGE_FILE_MACHINE_AMD64, IMAGE_FILE_MACHINE_AMD64, IMAGE_NT_OPTIONAL_HDR64_MAGIC},
        {"ARM64", IMAGE_FILE_MACHINE_ARM64, IMAGE_FILE_MACHINE_ARM64, IMAGE_NT_OPTIONAL_HDR64_MAGIC},
        {"I386", IMAGE_FILE_MACHINE_I386, IMAGE_FILE_MACHINE_I386, IMAGE_NT_OPTIONAL_HDR32_MAGIC},
        {"legacy entry", IMAGE_FILE_MACHINE_ARM64, IMAGE_FILE_MACHINE_AMD64, IMAGE_NT_OPTIONAL_HDR64_MAGIC, true},
        {"unknown machine", IMAGE_FILE_MACHINE_UNKNOWN, IMAGE_FILE_MACHINE_I386, IMAGE_NT_OPTIONAL_HDR32_MAGIC, false, false},
        {"ARM64EC object marker", 0xA641, IMAGE_FILE_MACHINE_I386, IMAGE_NT_OPTIONAL_HDR32_MAGIC, false, false},
    };

    const std::wstring executablePath = DetoursTestUtilities::GetCurrentExecutablePath();

    for (const TestCase& testCase : testCases)
    {
        BOOST_TEST_CONTEXT(testCase.Name)
        {
            DetoursTestUtilities::SuspendedProcess child(executablePath);
            BOOST_REQUIRE_MESSAGE(child.WasCreated(), "CreateProcessW failed: " << GetLastError());

            std::array<BYTE, imageSize> image = {};
            IMAGE_DOS_HEADER dosHeader = {};
            dosHeader.e_magic = IMAGE_DOS_SIGNATURE;
            dosHeader.e_lfanew = sizeof(dosHeader);
            std::memcpy(image.data(), &dosHeader, sizeof(dosHeader));

            IMAGE_NT_HEADERS32 ntHeaders = {};
            ntHeaders.Signature = IMAGE_NT_SIGNATURE;
            ntHeaders.FileHeader.Machine = IMAGE_FILE_MACHINE_I386;
            ntHeaders.FileHeader.NumberOfSections = 1;
            ntHeaders.FileHeader.SizeOfOptionalHeader = sizeof(ntHeaders.OptionalHeader);
            ntHeaders.FileHeader.Characteristics = IMAGE_FILE_EXECUTABLE_IMAGE;
            ntHeaders.OptionalHeader.Magic = IMAGE_NT_OPTIONAL_HDR32_MAGIC;
            ntHeaders.OptionalHeader.ImageBase = 0x400000;
            ntHeaders.OptionalHeader.SectionAlignment = clrRva;
            ntHeaders.OptionalHeader.FileAlignment = 512;
            ntHeaders.OptionalHeader.SizeOfHeaders = 512;
            ntHeaders.OptionalHeader.SizeOfImage = imageSize;
            ntHeaders.OptionalHeader.NumberOfRvaAndSizes = IMAGE_NUMBEROF_DIRECTORY_ENTRIES;
            ntHeaders.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR] =
                {clrRva, sizeof(IMAGE_COR20_HEADER)};
            std::memcpy(&image[sizeof(dosHeader)], &ntHeaders, sizeof(ntHeaders));

            IMAGE_SECTION_HEADER section = {};
            section.VirtualAddress = clrRva;
            section.Misc.VirtualSize = clrRva;
            section.SizeOfRawData = clrRva;
            section.Characteristics = IMAGE_SCN_CNT_INITIALIZED_DATA | IMAGE_SCN_MEM_READ;
            std::memcpy(
                &image[sizeof(dosHeader) + sizeof(ntHeaders)], &section, sizeof(section));

            IMAGE_COR20_HEADER clrHeader = {};
            clrHeader.cb = sizeof(clrHeader);
            clrHeader.Flags = COMIMAGE_FLAGS_ILONLY;
            std::memcpy(&image[clrRva], &clrHeader, sizeof(clrHeader));

            // Only this synthetic allocation is rewritten; the child never resumes.
            void* allocation = VirtualAllocEx(
                child.ProcessHandle(), nullptr, image.size(),
                MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
            BOOST_REQUIRE(allocation != nullptr);
            SIZE_T written = 0;
            BOOST_REQUIRE(WriteProcessMemory(
                child.ProcessHandle(), allocation, image.data(), image.size(), &written));
            BOOST_REQUIRE_EQUAL(written, image.size());

            HMODULE module = static_cast<HMODULE>(allocation);
            ProcessImageInformation before = {};
            BOOST_REQUIRE(TryReadProcessImage(
                child.ProcessHandle(), module, clrRva, before));
            BOOST_REQUIRE_EQUAL(before.Machine, IMAGE_FILE_MACHINE_I386);
            BOOST_REQUIRE(before.IsNeutralManagedImage);

            LPCSTR dlls[] = {"BuildXL.SyntheticPayload.dll"};
            const BOOL updated = testCase.UseLegacyEntry
                ? PinnedPublicDetoursUpdateImportsLegacy(child.ProcessHandle(), module, dlls, 1)
                : PinnedPublicDetoursUpdateImportsForMachine(
                    child.ProcessHandle(), module, testCase.TargetMachine, dlls, 1);
            const DWORD error = GetLastError();
            BOOST_REQUIRE_MESSAGE(
                (updated != FALSE) == testCase.ExpectedUpdate,
                "Unexpected import-update result, error: " << error);
            if (!testCase.ExpectedUpdate)
            {
                BOOST_CHECK_EQUAL(error, ERROR_NOT_SUPPORTED);
                std::vector<BYTE> unchanged(imageSize);
                SIZE_T read = 0;
                BOOST_REQUIRE(ReadProcessMemory(
                    child.ProcessHandle(), allocation, unchanged.data(), unchanged.size(), &read));
                BOOST_REQUIRE_EQUAL(read, unchanged.size());
                BOOST_CHECK_EQUAL_COLLECTIONS(
                    unchanged.begin(), unchanged.end(), image.begin(), image.end());
            }

            ProcessImageInformation after = {};
            BOOST_REQUIRE(TryReadProcessImage(
                child.ProcessHandle(), module, clrRva, after));
            BOOST_CHECK_EQUAL(after.OptionalHeaderMagic, testCase.ExpectedMagic);
            BOOST_CHECK_EQUAL(after.Machine, testCase.ExpectedMachine);
            BOOST_CHECK_EQUAL(after.IsNeutralManagedImage, !testCase.ExpectedUpdate);
        }
    }
}

BOOST_AUTO_TEST_CASE(RejectsImportUpdateFailureWithoutNativeError)
{
    std::wstring path = DetoursTestUtilities::GetCurrentExecutablePath();
    const size_t separator = path.find_last_of(L"\\/");
    BOOST_REQUIRE(separator != std::wstring::npos);
    path.resize(separator + 1);
    path.append(L"ImportUpdateFailureTestNatives.dll");
    const std::unique_ptr<std::remove_pointer_t<HMODULE>, decltype(&FreeLibrary)> library(
        LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS),
        FreeLibrary);
    BOOST_REQUIRE(library != nullptr);
    const auto exercise = reinterpret_cast<decltype(ExerciseImportUpdateFailure)*>(
        GetProcAddress(library.get(), "ExerciseImportUpdateFailure"));
    BOOST_REQUIRE(exercise != nullptr);
    std::vector<char> payloadPath(32768);
    const DWORD length = GetModuleFileNameA(library.get(), payloadPath.data(), static_cast<DWORD>(payloadPath.size()));
    BOOST_REQUIRE(length != 0 && length < payloadPath.size());

    for (BOOL classified : { TRUE, FALSE })
    {
        BOOST_TEST_CONTEXT("classified=" << classified)
        {
            ULONG calls = 0;
            const DWORD nativeError = exercise(ERROR_ACCESS_DENIED, classified, payloadPath.data(), &calls);
            BOOST_REQUIRE_EQUAL(calls, 1U);
            BOOST_CHECK_EQUAL(nativeError, ERROR_ACCESS_DENIED);
            const DWORD missingError = exercise(ERROR_SUCCESS, classified, payloadPath.data(), &calls);
            BOOST_REQUIRE_EQUAL(calls, 1U);
            BOOST_CHECK_EQUAL(missingError, ERROR_INTERNAL_ERROR);
        }
    }
}

BOOST_AUTO_TEST_SUITE_END()
