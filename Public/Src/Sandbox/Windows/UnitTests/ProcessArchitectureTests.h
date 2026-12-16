// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <ProcessArchitecture.h>
#include <ProcessImageReader.h>

#include <array>
#include <cstring>

BOOST_AUTO_TEST_SUITE(ProcessArchitectureTests)

BOOST_AUTO_TEST_CASE(ClassifiesSyntheticProcessEvidence)
{
    // ARM64EC objects and libraries use this internal marker, but final process images do not.
    constexpr USHORT Arm64EcObjectMachine = 0xA641;

    struct TestCase
    {
        USHORT ProcessMachine;
        USHORT ImageMachine;
        bool HasChpeMetadata;
        ProcessArchitecture ExpectedArchitecture;
    };

    const TestCase testCases[] = {
        {IMAGE_FILE_MACHINE_I386, IMAGE_FILE_MACHINE_I386, false, ProcessArchitecture::X86},
        {IMAGE_FILE_MACHINE_I386, IMAGE_FILE_MACHINE_I386, true, ProcessArchitecture::X86},
        {IMAGE_FILE_MACHINE_AMD64, IMAGE_FILE_MACHINE_AMD64, false, ProcessArchitecture::X64},
        {IMAGE_FILE_MACHINE_AMD64, IMAGE_FILE_MACHINE_AMD64, true, ProcessArchitecture::Arm64Ec},
        {IMAGE_FILE_MACHINE_ARM64, IMAGE_FILE_MACHINE_ARM64, false, ProcessArchitecture::Arm64},
        {IMAGE_FILE_MACHINE_ARM64, IMAGE_FILE_MACHINE_ARM64, true, ProcessArchitecture::Arm64},
        {
            IMAGE_FILE_MACHINE_I386,
            IMAGE_FILE_MACHINE_AMD64,
            false,
            ProcessArchitecture::Unsupported,
        },
        {
            IMAGE_FILE_MACHINE_AMD64,
            IMAGE_FILE_MACHINE_ARM64,
            false,
            ProcessArchitecture::Unsupported,
        },
        {
            IMAGE_FILE_MACHINE_ARM64,
            IMAGE_FILE_MACHINE_AMD64,
            true,
            ProcessArchitecture::Unsupported,
        },
        {
            Arm64EcObjectMachine,
            IMAGE_FILE_MACHINE_AMD64,
            true,
            ProcessArchitecture::Unsupported,
        },
        {
            IMAGE_FILE_MACHINE_UNKNOWN,
            IMAGE_FILE_MACHINE_UNKNOWN,
            false,
            ProcessArchitecture::Unsupported,
        },
    };

    for (const TestCase& testCase : testCases)
    {
        ProcessArchitectureEvidence evidence = {};
        evidence.ProcessMachine = testCase.ProcessMachine;
        evidence.ImageMachine = testCase.ImageMachine;
        evidence.HasChpeMetadata = testCase.HasChpeMetadata;

        BOOST_CHECK(
            ClassifyProcessArchitectureEvidence(evidence)
            == testCase.ExpectedArchitecture);
    }
}

BOOST_AUTO_TEST_CASE(ClassifiesNeutralManagedImagesFor64BitProcesses)
{
    constexpr DWORD imageSize = 8192;
    constexpr DWORD clrRva = 4096;
    constexpr DWORD clrHeaderSize = sizeof(IMAGE_COR20_HEADER);

    struct TestCase
    {
        PCSTR Name;
        IMAGE_DATA_DIRECTORY ClrDirectory;
        DWORD ClrHeaderSize;
        DWORD ClrFlags;
        bool ExpectedRead;
        bool ExpectedNeutral;
        ProcessArchitecture ExpectedArchitecture;
        USHORT ProcessMachine = IMAGE_FILE_MACHINE_AMD64;
    };

    const TestCase testCases[] = {
        {"neutral CLR", {clrRva, clrHeaderSize}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            true, true, ProcessArchitecture::X64},
        {"native PE32", {0, 0}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            true, false, ProcessArchitecture::Unsupported},
        {"mixed mode", {clrRva, clrHeaderSize}, clrHeaderSize, 0,
            true, false, ProcessArchitecture::Unsupported},
        {"32-bit required", {clrRva, clrHeaderSize}, clrHeaderSize,
            COMIMAGE_FLAGS_ILONLY | COMIMAGE_FLAGS_32BITREQUIRED,
            true, false, ProcessArchitecture::Unsupported},
        {"missing CLR RVA", {0, clrHeaderSize}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            false, false, ProcessArchitecture::Unsupported},
        {"missing CLR size", {clrRva, 0}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            false, false, ProcessArchitecture::Unsupported},
        {"short CLR directory", {clrRva, clrHeaderSize - 1}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            false, false, ProcessArchitecture::Unsupported},
        {"CLR beyond image", {imageSize, clrHeaderSize}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            false, false, ProcessArchitecture::Unsupported},
        {"overflowing CLR RVA", {MAXDWORD, clrHeaderSize}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            false, false, ProcessArchitecture::Unsupported},
        {"oversized CLR directory", {clrRva, MAXDWORD}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            false, false, ProcessArchitecture::Unsupported},
        {"short CLR header", {clrRva, clrHeaderSize}, clrHeaderSize - 1, COMIMAGE_FLAGS_ILONLY,
            false, false, ProcessArchitecture::Unsupported},
        {"CLR header beyond directory", {clrRva, clrHeaderSize}, clrHeaderSize + 1, COMIMAGE_FLAGS_ILONLY,
            false, false, ProcessArchitecture::Unsupported},
        {"ARM64 neutral CLR", {clrRva, clrHeaderSize}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            true, true, ProcessArchitecture::Arm64, IMAGE_FILE_MACHINE_ARM64},
        {"ARM64 native PE32", {0, 0}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            true, false, ProcessArchitecture::Unsupported, IMAGE_FILE_MACHINE_ARM64},
        {"ARM64 mixed mode", {clrRva, clrHeaderSize}, clrHeaderSize, 0,
            true, false, ProcessArchitecture::Unsupported, IMAGE_FILE_MACHINE_ARM64},
        {"ARM64 32-bit required", {clrRva, clrHeaderSize}, clrHeaderSize,
            COMIMAGE_FLAGS_ILONLY | COMIMAGE_FLAGS_32BITREQUIRED,
            true, false, ProcessArchitecture::Unsupported, IMAGE_FILE_MACHINE_ARM64},
        {"ARM64 malformed CLR", {MAXDWORD, clrHeaderSize}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            false, false, ProcessArchitecture::Unsupported, IMAGE_FILE_MACHINE_ARM64},
        {"x86 CLR keeps its existing class", {clrRva, clrHeaderSize}, clrHeaderSize, COMIMAGE_FLAGS_ILONLY,
            true, true, ProcessArchitecture::X86, IMAGE_FILE_MACHINE_I386},
    };

    for (const TestCase& testCase : testCases)
    {
        BOOST_TEST_CONTEXT(testCase.Name)
        {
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
            ntHeaders.OptionalHeader.SizeOfHeaders = 512;
            ntHeaders.OptionalHeader.SizeOfImage = imageSize;
            ntHeaders.OptionalHeader.NumberOfRvaAndSizes = IMAGE_NUMBEROF_DIRECTORY_ENTRIES;
            ntHeaders.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR] =
                testCase.ClrDirectory;
            std::memcpy(&image[sizeof(dosHeader)], &ntHeaders, sizeof(ntHeaders));

            IMAGE_COR20_HEADER clrHeader = {};
            clrHeader.cb = testCase.ClrHeaderSize;
            clrHeader.Flags = testCase.ClrFlags;
            std::memcpy(&image[clrRva], &clrHeader, sizeof(clrHeader));

            ProcessImageInformation imageInformation = {};
            void* imageBase = image.data();
            const bool read = TryReadProcessImage(
                GetCurrentProcess(),
                static_cast<HMODULE>(imageBase),
                clrRva,
                imageInformation);
            const DWORD error = GetLastError();

            BOOST_REQUIRE(read == testCase.ExpectedRead);
            if (!read)
            {
                BOOST_CHECK_EQUAL(error, ERROR_BAD_EXE_FORMAT);
                continue;
            }

            BOOST_CHECK_EQUAL(imageInformation.Machine, IMAGE_FILE_MACHINE_I386);
            BOOST_CHECK_EQUAL(imageInformation.OptionalHeaderMagic, IMAGE_NT_OPTIONAL_HDR32_MAGIC);
            BOOST_CHECK(!imageInformation.IsDll);
            BOOST_CHECK_EQUAL(imageInformation.IsNeutralManagedImage, testCase.ExpectedNeutral);

            ProcessArchitectureEvidence evidence = {};
            evidence.ProcessMachine = testCase.ProcessMachine;
            evidence.ImageMachine = imageInformation.Machine;
            evidence.HasChpeMetadata = imageInformation.HasChpeMetadata;
            evidence.IsNeutralManagedImage = imageInformation.IsNeutralManagedImage;

            BOOST_CHECK(
                ClassifyProcessArchitectureEvidence(evidence)
                == testCase.ExpectedArchitecture);

            if (testCase.ExpectedNeutral
                && (testCase.ProcessMachine == IMAGE_FILE_MACHINE_AMD64
                    || testCase.ProcessMachine == IMAGE_FILE_MACHINE_ARM64))
            {
                evidence.HasChpeMetadata = true;
                BOOST_CHECK(
                    ClassifyProcessArchitectureEvidence(evidence)
                    == ProcessArchitecture::Unsupported);
            }
        }
    }
}

BOOST_AUTO_TEST_SUITE_END()
