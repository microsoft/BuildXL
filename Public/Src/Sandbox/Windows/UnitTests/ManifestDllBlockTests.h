// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <DataTypes.h>
#include <DetouredProcessInjector.h>

#include <cstring>
#include <string>
#include <vector>

// The test fixture intentionally casts raw wire buffers and narrows their bounded sizes into uint32 fields.
#pragma warning(disable : 26429 26462 26472 26483)

BOOST_AUTO_TEST_SUITE(ManifestDllBlockTests)

namespace
{
    std::vector<unsigned char> CreateDllBlock(const std::vector<std::string>& strings)
    {
        size_t stringBlockSize = 0;
        for (const std::string& value : strings)
        {
            stringBlockSize += (value.size() + 4U) & ~3U;
        }

        const size_t headerSize = ManifestDllBlock::GetMinimumSize()
            + sizeof(ManifestDllBlock::OffsetType) * strings.size();
        std::vector<unsigned char> bytes(headerSize + stringBlockSize);
        ManifestDllBlock* block = reinterpret_cast<ManifestDllBlock*>(bytes.data());

#ifdef _DEBUG
        block->Tag = 0xD11B10CC;
#endif
        block->StringBlockSize = static_cast<ManifestDllBlock::OffsetType>(stringBlockSize);
        block->StringCount = static_cast<ManifestDllBlock::OffsetType>(strings.size());

        char* stringBlock = reinterpret_cast<char*>(block->DllOffsets + strings.size());
        size_t offset = 0;
        for (size_t index = 0; index < strings.size(); ++index)
        {
            block->DllOffsets[index] = static_cast<ManifestDllBlock::OffsetType>(offset);
            std::memcpy(stringBlock + offset, strings[index].c_str(), strings[index].size() + 1U);
            offset += (strings[index].size() + 4U) & ~3U;
        }

        return bytes;
    }
}

BOOST_AUTO_TEST_CASE(AcceptsX86X64PathBlock)
{
    std::vector<unsigned char> bytes = CreateDllBlock({"x86", "x64"});
    ManifestDllBlock* block = reinterpret_cast<ManifestDllBlock*>(bytes.data());
    const char* stringBlock = reinterpret_cast<const char*>(block->DllOffsets + block->StringCount);

    BOOST_CHECK(block->CheckValid(bytes.size()) == nullptr);
    BOOST_CHECK_EQUAL(stringBlock + block->DllOffsets[0], "x86");
    BOOST_CHECK_EQUAL(stringBlock + block->DllOffsets[1], "x64");
}

BOOST_AUTO_TEST_CASE(AcceptsX86X64Arm64PathBlock)
{
    std::vector<unsigned char> bytes = CreateDllBlock({"x86", "x64", "arm64"});
    ManifestDllBlock* block = reinterpret_cast<ManifestDllBlock*>(bytes.data());
    const char* stringBlock = reinterpret_cast<const char*>(block->DllOffsets + block->StringCount);

    BOOST_CHECK(block->CheckValid(bytes.size()) == nullptr);
    BOOST_CHECK_EQUAL(stringBlock + block->DllOffsets[2], "arm64");
}

BOOST_AUTO_TEST_CASE(RejectsFourPathBlock)
{
    std::vector<unsigned char> bytes =
        CreateDllBlock({"x86", "x64", "arm64", "unsupported"});
    ManifestDllBlock* block =
        reinterpret_cast<ManifestDllBlock*>(bytes.data());

    BOOST_CHECK(block->CheckValid(bytes.size()) != nullptr);
}

BOOST_AUTO_TEST_CASE(AppliesX86X64Arm64PathBlockToInjector)
{
    std::vector<unsigned char> bytes = CreateDllBlock({"x86", "x64", "arm64"});
    PCManifestDllBlock block = reinterpret_cast<PCManifestDllBlock>(bytes.data());

    GUID payloadGuid = {};
    DetouredProcessInjector injector(payloadGuid);
    BOOST_REQUIRE(injector.SetDlls(block));

    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    BOOST_CHECK(injector.ShouldUseProcessArchitectureRouting(capabilities));
}

BOOST_AUTO_TEST_CASE(RejectsUnsupportedStringCount)
{
    std::vector<unsigned char> bytes = CreateDllBlock({"x86"});
    ManifestDllBlock* block = reinterpret_cast<ManifestDllBlock*>(bytes.data());

    BOOST_CHECK(block->CheckValid(bytes.size()) != nullptr);
}

BOOST_AUTO_TEST_CASE(RejectsTruncatedBlock)
{
    std::vector<unsigned char> bytes = CreateDllBlock({"x86", "x64", "arm64"});
    ManifestDllBlock* block = reinterpret_cast<ManifestDllBlock*>(bytes.data());

    BOOST_REQUIRE(block->CheckValid(bytes.size()) == nullptr);
    BOOST_CHECK(block->CheckValid(bytes.size() - 1U) != nullptr);
}

BOOST_AUTO_TEST_CASE(RejectsInvalidOffset)
{
    std::vector<unsigned char> bytes = CreateDllBlock({"x86", "x64", "arm64"});
    ManifestDllBlock* block = reinterpret_cast<ManifestDllBlock*>(bytes.data());

    BOOST_REQUIRE(block->CheckValid(bytes.size()) == nullptr);
    block->DllOffsets[2] = block->StringBlockSize;

    BOOST_CHECK_EQUAL(block->CheckValid(bytes.size()), "ManifestDllBlock contains an invalid string offset.");
}

BOOST_AUTO_TEST_CASE(RejectsUnterminatedString)
{
    std::vector<unsigned char> bytes = CreateDllBlock({"x86", "x64", "arm64"});
    ManifestDllBlock* block = reinterpret_cast<ManifestDllBlock*>(bytes.data());
    char* stringBlock = reinterpret_cast<char*>(block->DllOffsets + block->StringCount);

    BOOST_REQUIRE(block->CheckValid(bytes.size()) == nullptr);
    std::memset(
        stringBlock + block->DllOffsets[1],
        'x',
        block->DllOffsets[2] - block->DllOffsets[1]);

    BOOST_CHECK(block->CheckValid(bytes.size()) != nullptr);
}

BOOST_AUTO_TEST_SUITE_END()
