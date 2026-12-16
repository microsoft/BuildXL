// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <ProcessPayloadValidator.h>

#include "TemporaryFileTestFixture.h"

#include <UniqueHandle.h>
#include <detours.h>

extern "C" __declspec(dllimport) BOOL WINAPI PinnedPublicDetoursEnumerateExports(
    HMODULE module,
    PVOID context,
    PF_DETOUR_ENUMERATE_EXPORT_CALLBACK callback);

#include <string>
#include <vector>

BOOST_AUTO_TEST_SUITE(ProcessPayloadValidatorTests)

using DetoursTestUtilities::TemporaryFile;

namespace
{
    std::wstring GetModulePath(PCWSTR moduleName)
    {
        HMODULE module = GetModuleHandleW(moduleName);
        BOOST_REQUIRE(module != nullptr);

        std::vector<wchar_t> path(32768);
        const DWORD length = GetModuleFileNameW(
            module,
            path.data(),
            static_cast<DWORD>(path.size()));

        BOOST_REQUIRE(length != 0);
        BOOST_REQUIRE(length < path.size());
        return std::wstring(path.data(), length);
    }

    std::wstring GetX86SystemDllPath()
    {
        std::vector<wchar_t> windowsDirectory(32768);
        const UINT length = GetWindowsDirectoryW(
            windowsDirectory.data(),
            static_cast<UINT>(windowsDirectory.size()));

        BOOST_REQUIRE(length != 0);
        BOOST_REQUIRE(length < windowsDirectory.size());
        return std::wstring(windowsDirectory.data(), length)
            + L"\\SysWOW64\\kernel32.dll";
    }

    std::wstring GetTestDeploymentPath(PCWSTR relativePath)
    {
        std::wstring executablePath = GetModulePath(nullptr);
        const size_t separator = executablePath.find_last_of(L"\\/");
        BOOST_REQUIRE(separator != std::wstring::npos);
        executablePath.resize(separator + 1);
        executablePath.append(relativePath);
        return executablePath;
    }

    class MappedImage
    {
    public:
        explicit MappedImage(const std::wstring& path)
        {
            m_file.reset(CreateFileW(
                path.c_str(),
                GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_DELETE,
                nullptr,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                nullptr));
            BOOST_REQUIRE(m_file.isValid());

            m_mapping.reset(CreateFileMappingW(
                m_file.get(),
                nullptr,
                PAGE_READONLY | SEC_IMAGE_NO_EXECUTE,
                0,
                0,
                nullptr));
            BOOST_REQUIRE(m_mapping.isValid());

            m_view = MapViewOfFile(
                m_mapping.get(),
                FILE_MAP_READ,
                0,
                0,
                0);
            BOOST_REQUIRE(m_view != nullptr);
        }

        ~MappedImage()
        {
            if (m_view != nullptr)
            {
                UnmapViewOfFile(m_view);
            }
        }

        HMODULE Module() const noexcept
        {
            return static_cast<HMODULE>(m_view);
        }

        MappedImage(const MappedImage&) = delete;
        MappedImage& operator=(const MappedImage&) = delete;
        MappedImage(MappedImage&&) = delete;
        MappedImage& operator=(MappedImage&&) = delete;

    private:
        unique_handle<> m_file;
        unique_handle<nullptr> m_mapping;
        PVOID m_view = nullptr;
    };

    struct ExportOrdinalSearch
    {
        ULONG RequiredOrdinal;
        bool Found = false;
    };

    BOOL CALLBACK FindExportOrdinal(
        PVOID context,
        ULONG ordinal,
        PCHAR,
        PVOID code)
    {
        auto* search = static_cast<ExportOrdinalSearch*>(context);
        if (ordinal == search->RequiredOrdinal && code != nullptr)
        {
            search->Found = true;
        }

        return TRUE;
    }
}

BOOST_AUTO_TEST_CASE(ChecksPayloadIdentityTable)
{
    // ARM64EC objects and libraries use this internal marker, but final payload DLLs do not.
    constexpr USHORT Arm64EcObjectMachine = 0xA641;

    ProcessImageInformation image = {};
    image.IsDll = true;

    image.Machine = IMAGE_FILE_MACHINE_I386;
    image.OptionalHeaderMagic = IMAGE_NT_OPTIONAL_HDR32_MAGIC;
    BOOST_CHECK(IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::X86));
    image.OptionalHeaderMagic = IMAGE_NT_OPTIONAL_HDR64_MAGIC;
    BOOST_CHECK(!IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::X86));

    image.Machine = IMAGE_FILE_MACHINE_AMD64;
    image.OptionalHeaderMagic = IMAGE_NT_OPTIONAL_HDR64_MAGIC;
    image.HasChpeMetadata = false;
    BOOST_CHECK(IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::X64));
    BOOST_CHECK(IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::Arm64Ec));

    image.HasChpeMetadata = true;
    BOOST_CHECK(!IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::Arm64Ec));
    BOOST_CHECK(!IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::X64));

    image.Machine = IMAGE_FILE_MACHINE_ARM64;
    image.HasChpeMetadata = false;
    BOOST_CHECK(IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::Arm64));

    image.HasChpeMetadata = true;
    BOOST_CHECK(!IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::Arm64));

    image.Machine = Arm64EcObjectMachine;
    BOOST_CHECK(!IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::Arm64Ec));

    image.IsDll = false;
    BOOST_CHECK(!IsProcessPayloadIdentityCompatible(
        image,
        ProcessArchitecture::Arm64));
}

BOOST_AUTO_TEST_CASE(ValidatesMappedX64Payload)
{
    const ProcessPayloadValidationResult result = ValidateProcessPayload(
        GetModulePath(L"BuildXLTestNatives.dll").c_str(),
        ProcessArchitecture::X64);

    BOOST_REQUIRE(
        result.Status == ProcessPayloadValidationStatus::Succeeded);
    BOOST_CHECK_EQUAL(result.Error, ERROR_SUCCESS);
    BOOST_CHECK(result.Image.ImageBase == nullptr);
    BOOST_CHECK_EQUAL(result.Image.Machine, IMAGE_FILE_MACHINE_AMD64);
    BOOST_CHECK_EQUAL(
        result.Image.OptionalHeaderMagic,
        IMAGE_NT_OPTIONAL_HDR64_MAGIC);
    BOOST_CHECK(!result.Image.HasChpeMetadata);
    BOOST_CHECK(result.Image.IsDll);
}

BOOST_AUTO_TEST_CASE(ValidatesMappedX86Payload)
{
    const ProcessPayloadValidationResult result = ValidateProcessPayload(
        GetX86SystemDllPath().c_str(),
        ProcessArchitecture::X86);

    BOOST_REQUIRE(
        result.Status == ProcessPayloadValidationStatus::Succeeded);
    BOOST_CHECK_EQUAL(result.Error, ERROR_SUCCESS);
    BOOST_CHECK_EQUAL(result.Image.Machine, IMAGE_FILE_MACHINE_I386);
    BOOST_CHECK_EQUAL(
        result.Image.OptionalHeaderMagic,
        IMAGE_NT_OPTIONAL_HDR32_MAGIC);
    BOOST_CHECK(result.Image.IsDll);
}

BOOST_AUTO_TEST_CASE(ValidatesDeployedPinnedPublicArm64PayloadIdentity)
{
    const ProcessPayloadValidationResult result = ValidateProcessPayload(
        GetTestDeploymentPath(L"DetoursServices2.dll").c_str(),
        ProcessArchitecture::Arm64);

    BOOST_REQUIRE(
        result.Status == ProcessPayloadValidationStatus::Succeeded);
    BOOST_CHECK_EQUAL(result.Error, ERROR_SUCCESS);
    BOOST_CHECK_EQUAL(result.Image.Machine, IMAGE_FILE_MACHINE_ARM64);
    BOOST_CHECK_EQUAL(
        result.Image.OptionalHeaderMagic,
        IMAGE_NT_OPTIONAL_HDR64_MAGIC);
    BOOST_CHECK(!result.Image.HasChpeMetadata);
    BOOST_CHECK(result.Image.IsDll);
}

BOOST_AUTO_TEST_CASE(DeployedPinnedPublicArm64PayloadExportsOrdinalOne)
{
    MappedImage payload(
        GetTestDeploymentPath(L"DetoursServices2.dll"));
    ExportOrdinalSearch search = {1};

    BOOST_REQUIRE(
        PinnedPublicDetoursEnumerateExports(
            payload.Module(),
            &search,
            FindExportOrdinal) != FALSE);
    BOOST_CHECK(search.Found);
}

BOOST_AUTO_TEST_CASE(RejectsMismatchedPayload)
{
    const ProcessPayloadValidationResult result = ValidateProcessPayload(
        GetModulePath(L"BuildXLTestNatives.dll").c_str(),
        ProcessArchitecture::Arm64);

    BOOST_CHECK(
        result.Status == ProcessPayloadValidationStatus::IdentityMismatch);
    BOOST_CHECK_EQUAL(result.Error, ERROR_BAD_EXE_FORMAT);
}

BOOST_AUTO_TEST_CASE(RejectsMissingPayload)
{
    ProcessPayloadValidationResult result = ValidateProcessPayload(
        L"",
        ProcessArchitecture::Arm64Ec);
    BOOST_CHECK(
        result.Status == ProcessPayloadValidationStatus::PathMissing);
    BOOST_CHECK_EQUAL(result.Error, ERROR_MOD_NOT_FOUND);

    TemporaryFile temporaryFile;
    temporaryFile.Delete();
    result = ValidateProcessPayload(
        temporaryFile.Path().c_str(),
        ProcessArchitecture::Arm64Ec);
    BOOST_CHECK(
        result.Status == ProcessPayloadValidationStatus::PathMissing);
    BOOST_CHECK_EQUAL(result.Error, ERROR_MOD_NOT_FOUND);
}

BOOST_AUTO_TEST_CASE(RejectsMalformedPayload)
{
    TemporaryFile temporaryFile;
    HANDLE file = CreateFileW(
        temporaryFile.Path().c_str(),
        GENERIC_WRITE,
        0,
        nullptr,
        TRUNCATE_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    BOOST_REQUIRE(file != INVALID_HANDLE_VALUE);

    const char invalidImage[] = "not a PE image";
    constexpr DWORD InvalidImageSize{sizeof(invalidImage)};
    DWORD bytesWritten = 0;
    const BOOL writeSucceeded = WriteFile(
        file,
        invalidImage,
        InvalidImageSize,
        &bytesWritten,
        nullptr);
    CloseHandle(file);

    BOOST_REQUIRE(writeSucceeded != FALSE);
    BOOST_REQUIRE_EQUAL(bytesWritten, InvalidImageSize);

    const ProcessPayloadValidationResult result = ValidateProcessPayload(
        temporaryFile.Path().c_str(),
        ProcessArchitecture::X64);
    BOOST_CHECK(
        result.Status == ProcessPayloadValidationStatus::MappingFailed
        || result.Status == ProcessPayloadValidationStatus::ImageReadFailed);
    BOOST_CHECK(result.Error != ERROR_SUCCESS);
}

BOOST_AUTO_TEST_SUITE_END()
