// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#pragma once

#include "stdafx.h"
#include "StringOperations.h"

#if _WIN32 || MAC_OS_LIBRARY
#include <string>
#include "DebuggingHelpers.h"
#endif // _WIN32 || MAC_OS_LIBRARY

#if _WIN32
// warning C26446: Prefer to use gsl::at() instead of unchecked subscript operator (bounds.4).
// warning C26485: Expression '...': No array to pointer decay (bounds.3).
// warning C26482: Only index into arrays using constant expressions (bounds.2).
// warning C26490: Don't use reinterpret_cast (type.1).
// warning C26497: You can attempt to make 'Check<FAM_FLAG>' constexpr unless it contains any undefined behavior (f.4).
// warning C26812: The enum type 'FileAccessPolicy' is unscoped. Prefer 'enum class' over 'enum' (Enum.3).
#pragma warning( disable : 26446 26485 26482 26490 26497 26812 )
#endif

#define NoUsn -1

// ----------------------------------------------------------------------------
// ENUMS
// ----------------------------------------------------------------------------

//
// Higher-order macro that enumerates all FileAccessManifestFlag name/value pairs.
// Accepts an arbitrary macro 'm' to which it passes each of the enumerated name/value
// pairs.  This macro should be used to generate the actual enum definition, as well as
// for any other utility methods that should uniformly apply to all enum flags.
//
// IMPORTANT: Keep this in sync with the C# version declared in FileAccessManifest.cs
//
#define FOR_ALL_FAM_FLAGS(m) \
    m(None,                               0x0)            \
    m(BreakOnAccessDenied,                0x1)            \
    m(FailUnexpectedFileAccesses,         0x2)            \
    m(DiagnosticMessagesEnabled,          0x4)            \
    m(ReportAllFileAccesses,              0x8)            \
    m(ReportAllFileUnexpectedAccesses,    0x10)           \
    m(MonitorNtCreateFile,                0x20)           \
    m(MonitorChildProcesses,              0x40)           \
    m(IgnoreCodeCoverage,                 0x80)           \
    m(ReportProcessArgs,                  0x100)          \
    m(ForceReadOnlyForRequestedReadWrite, 0x200)          \
    m(IgnoreReparsePoints,                0x400)          \
    m(NormalizeReadTimestamps,            0x800)          \
    m(IgnoreZwRenameFileInformation,      0x1000)         \
    m(IgnoreSetFileInformationByHandle,   0x2000)         \
    m(UseLargeNtClosePreallocatedList,    0x4000)         \
    m(UseExtraThreadToDrainNtClose,       0x8000)         \
    m(DisableDetours,                     0x10000)        \
    m(LogProcessData,                     0x20000)        \
    m(IgnoreGetFinalPathNameByHandle,     0x40000)        \
    m(LogProcessDetouringStatus,          0x80000)        \
    m(HardExitOnErrorInDetours,           0x100000)       \
    m(CheckDetoursMessageCount,           0x200000)       \
    m(IgnoreZwOtherFileInformation,       0x400000)       \
    m(MonitorZwCreateOpenQueryFile,       0x800000)       \
    m(IgnoreNonCreateFileReparsePoints,   0x1000000)      \
    m(IgnoreCreateProcessReport,          0x2000000)      \
    m(UseLargeEnumerationBuffer,          0x4000000)      \
    m(IgnorePreloadedDlls,                0x8000000)      \
    m(DirectoryCreationAccessEnforcement, 0x10000000)     \
    m(ProbeDirectorySymlinkAsDirectory,   0x20000000)     \
    m(IgnoreFullReparsePointResolving,    0x40000000)

//
// FileAccessManifestFlag enum definition
//
#define GEN_FAM_FLAG_ENUM_NAME_VALUE(name, value) name = value,
enum class FileAccessManifestFlag {
    FOR_ALL_FAM_FLAGS(GEN_FAM_FLAG_ENUM_NAME_VALUE)
};

DEFINE_ENUM_FLAG_OPERATORS(FileAccessManifestFlag)

//
// Checker function for FileAccessManifestFlag enums.
//
// Each generated function looks like:
//
//   inline book CheckDisableDetours(FileAccessManifestFlag flags) { return (flags & FileAccessManifestFlag::DisableDetours) != FileAccessManifestFlag::None; }
//
#define GEN_FAM_FLAG_CHECKER(flag_name, flag_value) \
  inline bool Check##flag_name(FileAccessManifestFlag flags) noexcept { return (flags & FileAccessManifestFlag::flag_name) != FileAccessManifestFlag::None; }
FOR_ALL_FAM_FLAGS(GEN_FAM_FLAG_CHECKER)

inline bool CheckReportAnyAccess(FileAccessManifestFlag flags, bool accessDenied) noexcept
{
    return
        CheckReportAllFileAccesses(flags) ||
        (accessDenied && CheckReportAllFileUnexpectedAccesses(flags));
}

//
// Keep this in sync with the C# version declared in FileAccessManifest.cs
//
#define FOR_ALL_FAM_EXTRA_FLAGS(m) \
    m(NoneExtra,                                         0x0) \
    m(ExplicitlyReportDirectoryProbes,                   0x1) \
    m(PreserveFileSharingBehaviour,                      0x2) \
    m(EnableLinuxPTraceSandbox,                          0x4) \
    m(EnableLinuxSandboxLogging,                         0x8) \
    m(AlwaysRemoteInjectDetoursFrom32BitProcess,        0x10) \
    m(UnconditionallyEnableLinuxPTraceSandbox,          0x20) \
    m(IgnoreDeviceIoControlGetReparsePoint,             0x40) \
    m(IgnoreUntrackedPathsInFullReparsePointResolving,  0x80) \
    m(MonitorCreateProcessAsUser,                       0x100) \
    m(SecurityInodeGetattrIsProbe,                      0x200)

enum class FileAccessManifestExtraFlag {
    FOR_ALL_FAM_EXTRA_FLAGS(GEN_FAM_FLAG_ENUM_NAME_VALUE)
};

DEFINE_ENUM_FLAG_OPERATORS(FileAccessManifestExtraFlag)

// Checker function for FileAccessManifestFlagExtra enum.
#define GEN_FAM_EXTRA_FLAG_CHECKER(flag_name, flag_value) \
  inline bool Check##flag_name(FileAccessManifestExtraFlag flags) noexcept { return (flags & FileAccessManifestExtraFlag::flag_name) != FileAccessManifestExtraFlag::NoneExtra; }
FOR_ALL_FAM_EXTRA_FLAGS(GEN_FAM_EXTRA_FLAG_CHECKER)

//
// CODESYNC: Keep this in sync with the C# version declared in Public\Src\Engine\Processes\FileAccessPolicy.cs
//
enum FileAccessPolicy
{
    // Allows a read attempt to succeed if the target file exists.
    FileAccessPolicy_AllowRead = 1,
    // Allows a write attempt to succeed, even if the target file doesn't exist.
    FileAccessPolicy_AllowWrite = 2,
    // Allows a read attempt to succeed if the target file does not exist.
    FileAccessPolicy_AllowReadIfNonExistent = 4,
    // Allows a directory to be created.
    FileAccessPolicy_AllowCreateDirectory = 8,

    // If set, then we will report attempts to access files under this scope that succeed (i.e., path and file present).
    // BuildXL uses this information to discover dynamic dependencies, such as #include-ed files.
    FileAccessPolicy_ReportAccessIfExistent = 0x10,

    /// If set, then we will report the USN just after a file open operation for a particular file, or under a scope
    /// to the access report file.  BuildXL uses this information to make sure that the same file version that's hashed that's actually read by a process.
    FileAccessPolicy_ReportUsnAfterOpen = 0x20,

    // If set, then we will report attempts to access files under this scope that fail due to the path or file being absent.
    // BuildXL uses this information to discover dynamic anti-dependencies, such as those on an #include search path, sneaky loader search paths, etc.
    FileAccessPolicy_ReportAccessIfNonExistent = 0x40,

    // If set, then we will report attempts to enumerate directories under this scope
    // BuildXL uses this information to discover dynamic anti-dependencies/directory enumerations, such as those on an #include search path, sneaky loader search paths, etc.
    FileAccessPolicy_ReportDirectoryEnumerationAccess = 0x80,

    // Allows a symlink creation to succeed.
    FileAccessPolicy_AllowSymlinkCreation = 0x100,

    // Allows the real timestamps for input files to be read under this scope. BuildXL always exposes the same consistent timestamp for input files to consuming pips unless
    // this flag is specified
    FileAccessPolicy_AllowRealInputTimestamps = 0x200,

    // Override writes allowed by policy based on file existence checks. 
    // Used mainly in the context of shared opaques, where the whole cone under the opaque root is write-allowed by policy (except known inputs).
    // This policy makes sure that writes on undeclared inputs that fall under the write-allowed cone are flagged as DFAs.
    // The way to determine undeclared inputs is based on file existence: if a pip tries to write into a file - allowed by policy - but
    // that was not created by the pip (i.e. the file was there before the first write), then it is a write on an undeclared input
    FileAccessPolicy_OverrideAllowWriteForExistingFiles = 0x400,

    // When checking if a handle or path is a directory, treat directory symlink as directory.
    FileAccessPolicy_TreatDirectorySymlinkAsDirectory = 0x800,

    // If set, full reparse point tracking should be done for this path/file
    FileAccessPolicy_EnableFullReparsePointParsing = 0x1000,

    // If set, then we will report all attempts to access files under this scope (whether existent or not).
    // BuildXL uses this information to discover dynamic dependencies, such as #include-ed files.
    FileAccessPolicy_ReportAccess = FileAccessPolicy_ReportAccessIfNonExistent | FileAccessPolicy_ReportAccessIfExistent,

    FileAccessPolicy_AllowAll = FileAccessPolicy_AllowRead | FileAccessPolicy_AllowReadIfNonExistent | FileAccessPolicy_AllowWrite | FileAccessPolicy_AllowCreateDirectory,
};

// Keep this in sync with the C# version declared in FileAccessStatus.cs
enum FileAccessStatus
{
    FileAccessStatus_None = 0,
    FileAccessStatus_Allowed = 1,
    FileAccessStatus_Denied = 2,
    FileAccessStatus_CannotDeterminePolicy = 3
};

// Keep this in sync with the C# version declared in ProcessDetouringStatus.cs
enum class ProcessDetouringStatus
{
    ProcessDetouringStatus_None = 0,
    ProcessDetouringStatus_Starting = 1,
    ProcessDetouringStatus_Created = 2,
    ProcessDetouringStatus_Injecting = 3,
    ProcessDetouringStatus_Resuming = 4,
    ProcessDetouringStatus_Resumed = 5,
    ProcessDetouringStatus_Cleanup = 7,
    ProcessDetouringStatus_Done = 8,
    ProcessDetouringStatus_Max = 9,
};

// Keep this in sync with the C# version declared in FileAccessManifest.cs
enum FileAccessBucketOffsetFlag
{
    ChainStart = 0x01,
    ChainContinuation = 0x02,
    ChainMask = 0x03
};

// ----------------------------------------------------------------------------
// STRUCTS
// ----------------------------------------------------------------------------

#ifndef _DEBUG
// This is needed here because we need a global DWORD to use to divide by zero.
// Do not include "globals.h" because it depends on "DataTypes.h" and circular dependencies are bad.
extern DWORD g_manifestSize;
#endif

extern unsigned long g_injectionTimeoutInMinutes;

// Generates a uint32_t tag, along with CheckValid() and AssertValid() methods.
//
// In debug builds (when _DEBUG is defined):
//   - Tag value is a sanity check to make sure that we are always looking at a valid record;
//   - CheckValid() checks if the value of the tag is as expected; if it is returns `nullptr`, otherwise returns an error message;
//   - AssertValid() asserts (by calling `assert`) that the tag is valid (i.e., `CheckValid()` returns `nullptr`).
//
// In release builds:
//   - no tag field is generated;
//   - CheckValid() always returns `nullptr`;
//   - AssertValid() is empty.
#ifdef _DEBUG
#define GENERATE_TAG(type_name, tag_value)                          \
    typedef uint32_t TagType;                                       \
    TagType Tag;                                                    \
    inline const char* CheckValid() const noexcept {                \
        return (this->Tag != (uint32_t)tag_value)                   \
             ? "Wrong " #type_name " tag. Expected " #tag_value "." \
             : nullptr;                                             \
    }                                                               \
    inline void AssertValid() const noexcept {                      \
         assert(CheckValid() == nullptr);                           \
    }
#else
#define GENERATE_TAG(type_name, tag_value) \
    inline const char* CheckValid() const noexcept { return nullptr; } \
    inline void AssertValid() const noexcept { }
#endif

// ==========================================================================
// == ManifestDebugFlag
// ==========================================================================
typedef struct ManifestDebugFlag_t
{
    typedef uint32_t    FlagType;
    FlagType            Flag;

    inline const char* CheckValid() const noexcept
    {
#ifdef _DEBUG
        if (this->Flag != 0xDB600001)
        {
            return "The manifest blob is not a Debug-type manifest.";
        }
#else
        if (this->Flag != 0xDB600000)
        {
            return "The manifest blob is not a Release-type manifest.";
        }
#endif
        return nullptr;
    }

    inline bool CheckValidityAndHandleInvalid() const
    {
#ifdef _DEBUG
        // 0xDB600001 => "debug 1 (on)"
        assert(this->Flag == 0xDB600001);
        if (this->Flag != 0xDB600001)
        {
            Dbg(L"The manifest blob is not a Debug-type manifest. ManifestDebugFlag is %x", this->Flag);
            wprintf(L"The manifest blob is not a Debug-type manifest. ManifestDebugFlag is %x", this->Flag);
            // If the manifest debug flag doesn't match, just return false, so we continue without detouring processes.
            // We already logged that there is a mismatch. Also the message is logged to the debug output console.
            // And just in case it is also printed to the console.
            return false;
        }
#else
        // 0xDB600000 => "debug 0 (off)"
        if (this->Flag != 0xDB600000)
        {
            Dbg(L"The manifest blob is not a Release-type manifest. ManifestDebugFlag is %x", this->Flag);
            wprintf(L"The manifest blob is not a Release-type manifest. ManifestDebugFlag is %x", this->Flag);
            // If the manifest debug flag doesn't match, just return false, so we continue without detouring processes.
            // We already logged that there is a mismatch. Also the message is logged to the debug output console.
            // And just in case it is also printed to the console.
            // The old crashing code could lead to a undefined behaviour since it is called from the DLL's attach process handler
            // a crash could lead to many (even infinite) attempts to load the DLL.
            return false;
        }
#endif
        return true;
    }

    /// GetSize
    ///
    /// There are no variable-length members, so the length of this struct can be determined using sizeof.
    size_t GetSize() const noexcept
    {
        return sizeof(ManifestDebugFlag_t);
    }
} ManifestDebugFlag;
typedef const ManifestDebugFlag * PCManifestDebugFlag;

// ==========================================================================
// == ManifestInjectionTimeout
// ==========================================================================
typedef struct ManifestInjectionTimeout_t
{
    typedef uint32_t    FlagType;
    FlagType            Flags;

    inline const char* CheckValid() const noexcept
    {
        if (this->Flags <= 0)
        {
            return "The manifest blob timeout value must be greater than 0";
        }

        return nullptr;
    }

    inline bool CheckValidityAndHandleInvalid() const
    {
        // This should never be 0 or less.
        if (this->Flags <= 0)
        {
#ifdef _DEBUG
            assert(false); // For easy debugging/attaching.
#endif // _DEBUG
            Dbg(L"Error: The manifest blob timeout value (in minutes) is %u. It should be bigger than 0.", this->Flags);
            wprintf(L"Error: The manifest blob timeout value (in minutes) is %u. It should be bigger than 0.", this->Flags);
            // If the manifest debug flag doesn't match, just return false, so we continue without detouring processes.
            // We already logged that there is a mismatch. Also the message is logged to the debug output console.
            // And just in case it is also printed to the console.
            // The old crashing code could lead to a undefined behaviour since it is called from the DLL's attach process handler
            // a crash could lead to many (even infinite) attempts to load the DLL.
            return false;
        }

        return true;
    }

    /// GetSize
    ///
    /// There are no variable-length members, so the length of this struct can be determined using sizeof.
    size_t GetSize() const noexcept
    {
        return sizeof(ManifestInjectionTimeout_t);
    }
} ManifestInjectionTimeout;
typedef const ManifestInjectionTimeout * PCManifestInjectionTimeout;

// ==========================================================================
// == ManifestTranslatePathsStrings
// ==========================================================================
typedef struct ManifestTranslatePathsStrings_t
{
    GENERATE_TAG("ManifestTranslatePathsStrings", 0xABCDEF02)

    typedef uint32_t    CountType;
    CountType           Count;

    /// There are no variable-length members, so the length of this struct can be determined using sizeof.
    inline size_t GetSize() const noexcept
    {
        return sizeof(ManifestTranslatePathsStrings_t);
    }
} ManifestTranslatePathsStrings_t;
typedef const ManifestTranslatePathsStrings_t * PManifestTranslatePathsStrings;

// ==========================================================================
// == ManifestChildProcessesToBreakAwayFromJob
// ==========================================================================
typedef struct ManifestChildProcessesToBreakAwayFromJob_t
{
    GENERATE_TAG("ChildProcessesToBreakAwayFromJob", 0xABCDEF05)

    typedef uint32_t    CountType;
    CountType           Count;

    /// There are no variable-length members, so the length of this struct can be determined using sizeof.
    size_t GetSize() const noexcept
    {
        return sizeof(ManifestChildProcessesToBreakAwayFromJob_t);
    }
} ManifestChildProcessesToBreakAwayFromJob_t;
typedef const ManifestChildProcessesToBreakAwayFromJob_t* PManifestChildProcessesToBreakAwayFromJob;

// ==========================================================================
// == ManifestInternalDetoursErrorNotificationFileString
// ==========================================================================
typedef struct ManifestInternalDetoursErrorNotificationFileString_t
{
    GENERATE_TAG("ManifestInternalDetoursErrorNotificationFileString", 0xABCDEF03)

    inline size_t GetSize() const noexcept
    {
#if !_WIN32 && !_DEBUG
        return 0;
#else
        return sizeof(ManifestInternalDetoursErrorNotificationFileString_t);
#endif
    }
} ManifestInternalDetoursErrorNotificationFileString_t;
typedef const ManifestInternalDetoursErrorNotificationFileString_t * PManifestInternalDetoursErrorNotificationFileString;

// ==========================================================================
// == ManifestFlags
// ==========================================================================
typedef struct ManifestFlags_t
{
    GENERATE_TAG("ManifestFlags", 0xF1A6B10C);

    typedef uint32_t    FlagsType;
    FlagsType           Flags;

    /// GetSize
    ///
    /// There are no variable-length members, so the length of this struct can be determined using sizeof.
    size_t GetSize() const noexcept
    {
        return sizeof(ManifestFlags_t);
    }
} ManifestFlags;
typedef const ManifestFlags * PCManifestFlags;

// ==========================================================================
// == ManifestExtraFlags
// ==========================================================================
typedef struct ManifestExtraFlags_t
{
    GENERATE_TAG("ManifestExtraFlags", 0xF1A6B10D)

    typedef uint32_t    ExtraFlagsType;
    ExtraFlagsType      ExtraFlags;

    /// GetSize
    ///
    /// There are no variable-length members, so the length of this struct can be determined using sizeof.
    size_t GetSize() const noexcept
    {
        return sizeof(ManifestExtraFlags_t);
    }
} ManifestExtraFlags;
typedef const ManifestExtraFlags * PCManifestExtraFlags;

// ==========================================================================
// == ManifestPipId
// ==========================================================================
typedef struct ManifestPipId_t
{
    GENERATE_TAG("ManifestPipId", 0xF1A6B10E)

#ifdef _DEBUG
    uint32_t padding; // Padding needed since a struct of int and int64 has extra padding, so the int64 is properly aligned.
#endif

    typedef uint64_t    PipIdType;
    PipIdType           PipId;

    /// GetSize
    ///
    /// There are no variable-length members, so the length of this struct can be determined using sizeof.
    size_t GetSize() const noexcept
    {
        return sizeof(ManifestPipId_t);
    }
} ManifestPipId;
typedef const ManifestPipId * PCManifestPipId;

// ==========================================================================
// == ManifestReport
// ==========================================================================
typedef struct ManifestReport_t
{
    GENERATE_TAG("ManifestReport", 0xFEEDF00D)

    typedef uint32_t    SizeType;
    typedef PathChar    ReportPathType;
    typedef int         ReportHandleType32Bit;
    typedef union ReportType_t
    {
        ReportPathType          ReportPath[ANYSIZE_ARRAY];
        ReportHandleType32Bit   ReportHandle32Bit;
    } ReportType;

    SizeType            Size;
    ReportType          Report;

    /// IsReportHandle
    ///
    /// If the bottom bit of the Size is 1, then the next field is an integer
    /// representing the handle to the report file.
    /// Otherwise, the next field is a path to a report file.
    bool IsReportHandle() const noexcept
    {
        return (Size & 0x1) == 1;
    }

    /// IsReportPresent
    ///
    /// If the size is nonzero then the report is present, otherwise we have an empty report line.
    bool IsReportPresent() const noexcept
    {
        return Size > 0;
    }

    /// GetSize
    ///
    /// Calculate the size of this structure by fields which exist for this struct (excluding the union),
    /// and if the report is present, mask out the lowest bit of the size to find out how large the union was.
    size_t GetSize() const noexcept
    {
        size_t size = 0;

#ifdef _DEBUG
        size += sizeof(TagType);
#endif

        size += sizeof(SizeType);
        size += static_cast<size_t>(Size & ~0x1); // mask out low-order bit to get the actual size of the next field

        return size;
    }
} ManifestReport;
typedef const ManifestReport * PCManifestReport;

// ==========================================================================
// == ManifestDllBlock
// ==========================================================================
typedef struct ManifestDllBlock_t
{
    GENERATE_TAG("ManifestDllBlock", 0xD11B10CC)

    typedef uint32_t    OffsetType;
    typedef CHAR        DllStringType; // $Note(bxl-team): cannot be WCHAR because IMAGE_EXPORT_DIRECTORY used by detours only supports ASCII
    typedef const DllStringType *PCDllStringType;

    static constexpr OffsetType X86X64PathCount = 2U;
    static constexpr OffsetType X86X64Arm64PathCount = 3U;
    static constexpr size_t DllX86Index = 0U;
    static constexpr size_t DllX64Index = 1U;
    static constexpr size_t DllArm64Index = 2U;

    OffsetType          StringBlockSize;
    OffsetType          StringCount;
    OffsetType          DllOffsets[ANYSIZE_ARRAY];
    //The strings follow the table of offsets
    //DllStringType       StringBlock[ANYSIZE_ARRAY];

    static constexpr size_t GetMinimumSize() noexcept
    {
#ifdef _DEBUG
        return sizeof(OffsetType) * 2U + sizeof(TagType);
#else
        return sizeof(OffsetType) * 2U;
#endif
    }

    /// Validates the DLL block produced by managed FileAccessManifest.WriteDllBlock: a string count,
    /// offset table and four-byte-padded strings holding the x86/x64[/ARM64] Detours DLL paths.
    /// Rejects truncated or malformed payloads before callers read the paths; terminator scans stay within validated bounds.
    /// The caller must guarantee GetMinimumSize() bytes are readable: StringCount is read before the size check.
    /// Returns nullptr on success, otherwise an error describing why the block cannot be consumed.
    const char* CheckValid(size_t availableSize) const noexcept
    {
        const char* tagError = CheckValid();
        if (tagError != nullptr)
        {
            return tagError;
        }

        if (StringCount != X86X64PathCount
            && StringCount != X86X64Arm64PathCount)
        {
            return "ManifestDllBlock must contain two or three strings.";
        }

        const size_t headerSize = GetMinimumSize() + sizeof(OffsetType) * StringCount;
        if (availableSize < headerSize || StringBlockSize > availableSize - headerSize)
        {
            return "ManifestDllBlock exceeds the available payload.";
        }

        // The low two bits (0x3) must be clear: FileAccessManifest.WriteDllBlock serializes four-byte-padded strings.
        if (StringBlockSize == 0U || (StringBlockSize & 0x3U) != 0U)
        {
            return "ManifestDllBlock string data must be nonempty and four-byte aligned.";
        }

        for (size_t index = 0; index < StringCount; ++index)
        {
            const OffsetType offset = DllOffsets[index];
            if (offset >= StringBlockSize || (offset & 0x3U) != 0U)
            {
                return "ManifestDllBlock contains an invalid string offset.";
            }

            if ((index == 0U && offset != 0U)
                || (index > 0U && offset <= DllOffsets[index - 1U]))
            {
                return "ManifestDllBlock string offsets are not strictly increasing.";
            }
        }

        PCDllStringType stringBlock = reinterpret_cast<PCDllStringType>(DllOffsets + StringCount);
        if (stringBlock == nullptr)
        {
            return "ManifestDllBlock string data is missing.";
        }

        for (size_t index = 0; index < StringCount; ++index)
        {
            const size_t end = index + 1U < StringCount
                ? DllOffsets[index + 1U]
                : StringBlockSize;
            bool isNullTerminated = false;

            for (size_t position = DllOffsets[index]; position < end; ++position)
            {
                if (stringBlock[position] == '\0')
                {
                    isNullTerminated = true;
                    break;
                }
            }

            if (!isNullTerminated)
            {
                return "ManifestDllBlock contains a string without a terminator.";
            }
        }

        return nullptr;
    }

    /// GetDllString
    ///
    /// Calculate the location of the dll string at index and return that string.
    PCDllStringType GetDllString(size_t index) const noexcept
    {
        assert(index < StringCount);
        PCDllStringType stringBlock = reinterpret_cast<PCDllStringType>(DllOffsets + StringCount);
        assert(stringBlock != nullptr);
        return &stringBlock[DllOffsets[index]];
    }

#pragma warning( push )
// warning C26451: Arithmetic overflow: Using operator '+' on a 4 byte value and then casting the result to a 8 byte value. Cast the value to the wider type before calling operator '+' to avoid overflow (io.2).
#pragma warning( disable : 26451)
    /// GetSize
    ///
    /// Calculate the size of this structure by fields which exist for this struct, and the total
    /// size of the StringBlock (in StringBlockSize).
    size_t GetSize() const noexcept
    {
        size_t size = GetMinimumSize();
        size += sizeof(OffsetType) * StringCount;
        size += StringBlockSize;

        return size;
    }
#pragma warning( pop )
} ManifestDllBlock;
typedef const ManifestDllBlock * PCManifestDllBlock;

// ==========================================================================
// == ManifestSubstituteProcessExecutionShim
// ==========================================================================
typedef struct ManifestSubstituteProcessExecutionShim_t
{
    GENERATE_TAG("ManifestSubstituteProcessExecutionShim", 0xABCDEF04)

    // When nonzero and process substitution is active, determines whether
    // all processes are shimmed except any in the ShimProcessMatch entries,
    // or whether to shim all except the matches.
    uint32_t ShimAllProcesses;

    // Followed by 3 WriteChars string, for substitute process shim path, 32-bit plugin path,
    // and 64-bit plugin path. Then, followed by a custom collection consisting of N entries where each entry
    // is 2 WriteChars strings.

    /// GetSize
    ///
    /// Calculate the size of this structure by fields which exist for this struct, and the total
    /// size of the StringBlock (in StringBlockSize).
    size_t GetSize() const noexcept
    {
        return sizeof(ManifestSubstituteProcessExecutionShim_t);
    }
} ManifestSubstituteProcessExecutionShim_t;
typedef const ManifestSubstituteProcessExecutionShim_t * PCManifestSubstituteProcessExecutionShim;

// ==========================================================================
// == ManifestRecord
// ==========================================================================
typedef struct ManifestRecord_t
{
    typedef const ManifestRecord_t * PCManifestRecord; // typedef in inner scope for expressive power

    GENERATE_TAG("ManifestRecord", 0xF00DCAFE)

    typedef uint32_t    HashType;
    typedef uint32_t    PolicyType;
    typedef uint32_t    PathIdType;
    typedef uint32_t    ExpectedUsnPartType;
    typedef uint32_t    BucketCountType;
    typedef uint32_t    ChildOffsetType;
    typedef PCPathChar  PartialPathType;

    HashType            Hash;
    PolicyType          ConePolicy;
    PolicyType          NodePolicy;
    PathIdType          PathId;
    ExpectedUsnPartType ExpectedUsnLo, ExpectedUsnHi; // we split this value up as we don't want to introduce 64-bit alignment here (USN is a 64-bit integer)
    BucketCountType     BucketCount;
    ChildOffsetType     Buckets[ANYSIZE_ARRAY];
    // PartialPathType PartialPath (after the end of the Buckets array)

#pragma warning( push )
// warning C26472: Don't use a static_cast for arithmetic conversions. Use brace initialization, gsl::narrow_cast or gsl::narrow (type.1).
#pragma warning( disable : 26472)
    inline USN GetExpectedUsn() const noexcept {
        return ((static_cast<USN>(this->ExpectedUsnHi)) << 32) | this->ExpectedUsnLo;
    }

    inline DWORD GetPathId() const noexcept {
        return static_cast<DWORD>(this->PathId);
    }

    inline FileAccessPolicy GetConePolicy() const noexcept {
        return static_cast<FileAccessPolicy>(this->ConePolicy);
    }

    // If a specific policy was set for this node, leaving its underlying scope explicitly out, that one is returned. Otherwise, the regular scope
    // policy also applies for this node
    inline FileAccessPolicy GetNodePolicy() const noexcept {
        return static_cast<FileAccessPolicy>(this->NodePolicy);
    }
#pragma warning( pop )

    PCManifestRecord GetChildRecord(BucketCountType index) const noexcept
    {
        assert(index < this->BucketCount);

        const ChildOffsetType childOffset = this->Buckets[index];
        if (childOffset == 0)
        {
            return nullptr;
        }

        PCManifestRecord childRecord = reinterpret_cast<PCManifestRecord>(reinterpret_cast<const BYTE *>(this) + (childOffset & ~FileAccessBucketOffsetFlag::ChainMask));
        assert(childRecord != nullptr);
        childRecord->AssertValid();

        return childRecord;
    }

    bool IsCollisionChainStart(BucketCountType index) const noexcept
    {
        assert(index < this->BucketCount);

        const ChildOffsetType childOffset = this->Buckets[index];
        return (childOffset & FileAccessBucketOffsetFlag::ChainStart) != 0;
    }

    bool IsCollisionChainContinuation(BucketCountType index) const noexcept
    {
        assert(index < this->BucketCount);

        const ChildOffsetType childOffset = this->Buckets[index];
        return (childOffset & FileAccessBucketOffsetFlag::ChainContinuation) != 0;
    }

    PartialPathType GetPartialPath() const noexcept
    {
        const BucketCountType numBuckets = this->BucketCount;
        const PartialPathType path = reinterpret_cast<PartialPathType>(&(this->Buckets[numBuckets]));

        return path;
    }

    __success(return)
    bool FindChild(
        __in  PCPathChar target,
        __in  size_t targetLength,
        __out PCManifestRecord& child) const;
} ManifestRecord;
typedef const ManifestRecord * PCManifestRecord; // duplicated for use in scopes outside of the struct

// ==========================================================================
// == SpecialProcessKind
// ==========================================================================
// Characterization of the currently running process
// These are special processes for which we remove some artificial file accesses from reporting.
// We should not detour anything if the process is WinDbg.
enum class SpecialProcessKind {
    NotSpecial,
    WinDbg,
    RC,
    CCCheck,
    CCRewrite,
    CCRefGen,
    CCDocGen,
    Csc,
    Cvtres,
    Resonexe,
    Mt
};
