// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#pragma once
#include "DataTypes.h"
#include "UniqueHandle.h"
#include "DebuggingHelpers.h"
#include "ProcessArchitectureDetector.h"

using std::unique_ptr;
using std::vector;
using std::string;

struct ProcessInjectionCapabilities;

// This class does drive mapping and injection of payload and DLL into
// a process. It may do it directly or remotely. The remote injection
// is required when a WOW64 process creates a child. Exact conditions
// are in NeedRemoteInjection method. Do do it, just send a request
// via an inherited pip to the top-of-the-process-tree server.
//
// The class can be created by C# code with the data to be used, or
// it can be initialized from the previously injected payload by
// during child process startup.
class DetouredProcessInjector
{
private:
    // Native unit tests reach the private routing members through this class.
    friend class DetouredProcessInjectorTestability;

    uint32_t _tag;            // this value is a sanity check to make sure that we are looking at a valid object

    // A flag set for wow64 process
    static bool s_isWow64Process;

    // A flag set for 64 bit process
    static bool s_is64BitProcess;

    // Minimum number of handles required
    static const uint32_t c_minHandleCount = 3;

    static const uint32_t c_buildxlInjectorTag = 0xD031B09E;      // DOMIno BONE

    // We own these handles
    unique_handle<INVALID_HANDLE_VALUE> _mapDirectory;
    unique_handle<INVALID_HANDLE_VALUE> _remoteInjectorPipe;
    unique_handle<INVALID_HANDLE_VALUE> _reportPipe;
    unique_ptr<unsigned char[]> _payload = nullptr;
    uint32_t _payloadSize = 0;
    vector<HANDLE> _otherHandles;
    string _dllX86;
    string _dllX64;
    string _dllArm64;
    uint32_t _dllPathCount = ManifestDllBlock::X86X64PathCount;
    GUID _payloadGuid;
    ProcessMachineCapabilities _processMachineCapabilities;
    bool _probeProcessMachineCapabilities = false;
    bool _alwaysRemoteInjectFromWow64Process = false;
    bool _initialized = false;

    CRITICAL_SECTION _injectorLock;

    class LockGuard
    {
    private:
        CRITICAL_SECTION &_lock;
    public:
        LockGuard(CRITICAL_SECTION &lock) noexcept : _lock(lock) { EnterCriticalSection(&_lock); }
        ~LockGuard() { LeaveCriticalSection(&_lock); }
        LockGuard() = delete;
        LockGuard(const LockGuard&) = delete;
        LockGuard& operator=(LockGuard const &) = delete;
        LockGuard(LockGuard&&) = delete;
        LockGuard& operator=(LockGuard&&) = delete;
    };

    // Convert uint64 to HANDLE
    static inline HANDLE Uint64ToHandle(uint64_t value) noexcept
    {
        if (s_is64BitProcess)
        {
            return reinterpret_cast<HANDLE>(value);
        }
        else {
            ULARGE_INTEGER handleValue = {};
            handleValue.QuadPart = value;
            return ULongToHandle(handleValue.LowPart);
        }
    }

    // Duplicate handle for the specified process and convert the new handle to uint64
    static inline uint64_t DuplicateHandleToUint64(HANDLE processHandle, HANDLE value) noexcept
    {
        HANDLE targetValue = INVALID_HANDLE_VALUE;
        if (value == INVALID_HANDLE_VALUE ||
                !DuplicateHandle(GetCurrentProcess(), value, processHandle, &targetValue, 0, TRUE, DUPLICATE_SAME_ACCESS)) {
            targetValue = INVALID_HANDLE_VALUE;
        }

        return HandleToUint64(targetValue);
    }

    // Check if the injection can only happen remotely.
    // We should be able to do all we need in all cases, except WOW64 to Native 64 bit
    // process. For now we have an additional condition for WOW64 to WOW64 bit process
    // when we need to do drive mapping due to a kernel thunk bug in WOW64.
    //
    // Disable the warning about processHandle being unused and
    // change the check to the one commented out when the bug is fixed.
#pragma warning( push )
#pragma warning( disable: 4100 )
    inline bool NeedRemoteInjection(HANDLE processHandle) noexcept
    {
        return s_isWow64Process && (_alwaysRemoteInjectFromWow64Process || _mapDirectory.isValid() || !isWow64Process(processHandle));
    }
#pragma warning( pop )

    LPCSTR PayloadPath(ProcessArchitecture architecture) const noexcept
    {
        switch (architecture)
        {
        case ProcessArchitecture::X86:
            return _dllX86.c_str();
        case ProcessArchitecture::X64:
        case ProcessArchitecture::Arm64Ec:
            return _dllX64.c_str();
        case ProcessArchitecture::Arm64:
            return _dllArm64.c_str();
        case ProcessArchitecture::Unsupported:
            return "";
        }

        return "";
    }

    ProcessInjectionCapabilities GetProcessInjectionCapabilities() const noexcept;
    DWORD InjectProcess(
        HANDLE processHandle,
        DWORD processId,
        bool inheritedHandles,
        const ProcessInjectionCapabilities& injectionCapabilities);
    DWORD LocalInjectProcess(
        HANDLE processHandle,
        bool inheritedHandles,
        LPCSTR dll,
        HMODULE imageBase,
        WORD targetMachine);
    DWORD CompleteLocalInjectProcess(
        HANDLE processHandle,
        bool inheritedHandles);

    // Computes the wrapper size for the format documented by Init and written by LocalInjectProcess in DetouredProcessInjector.cpp.
    // Includes two uint32_t fields, the three required uint64_t handles (map directory, injector pipe, report pipe),
    // extra handles and payload bytes. Arithmetic is widened to 64 bits; assert checks overflow only in debug.
    // Manifest payloads and handle lists are far below 4 GB in practice; this is not a release-time size check.
    uint32_t inline WrapperSize() const noexcept
    {
        uint64_t handleCount = c_minHandleCount;
        handleCount += _otherHandles.size();

        ULARGE_INTEGER wrapperSize = {};
        wrapperSize.QuadPart =
            2ULL * sizeof(uint32_t)
            + handleCount * sizeof(uint64_t)
            + _payloadSize;
        assert(wrapperSize.HighPart == 0);
        return wrapperSize.LowPart;
    }
public:
    // Check if the process is wow64
    static bool isWow64Process(HANDLE processHandle) noexcept;
    
    // Defer the host capability probe until an ARM64 payload makes architecture routing possible.
    DetouredProcessInjector(const GUID &payloadGuid)
        : DetouredProcessInjector(
            payloadGuid,
            ProcessMachineCapabilities())
    {
        _probeProcessMachineCapabilities = true;
    }

    DetouredProcessInjector(
        const GUID &payloadGuid,
        const ProcessMachineCapabilities &processMachineCapabilities)
        : _tag(c_buildxlInjectorTag),
          _payloadGuid(payloadGuid),
          _processMachineCapabilities(processMachineCapabilities)
    {
        InitializeCriticalSection(&_injectorLock);
    }

    ~DetouredProcessInjector()
    {
        DeleteCriticalSection(&_injectorLock);
    }

    // Populate the data from the serialized wrapper.
    bool Init(LPCBYTE payloadWrapper, std::wstring& errorMessage, _Out_ LPCBYTE* payload, _Out_ uint32_t& payloadSize);
    void Init(HANDLE remoteInterjectorPipe, HANDLE reportPipe,
        uint32_t payloadSize, LPCBYTE payload,
        uint32_t otherHandleCount, PHANDLE otherHandles);

    void SetPayload(LPCBYTE payload, uint32_t payloadSize);

    // Set the dll paths to be injected
    void inline SetDlls(LPCSTR dllX86, LPCSTR dllX64)
    {
        _dllX86 = dllX86;
        _dllX64 = dllX64;
        _dllArm64.clear();
        _dllPathCount = ManifestDllBlock::X86X64PathCount;
    }

    void inline SetDlls(LPCSTR dllX86, LPCSTR dllX64, LPCSTR dllArm64)
    {
        _dllX86 = dllX86;
        _dllX64 = dllX64;
        _dllArm64 = dllArm64;
        _dllPathCount = ManifestDllBlock::X86X64Arm64PathCount;
        if (_probeProcessMachineCapabilities && !_dllArm64.empty())
        {
            _processMachineCapabilities = GetCurrentProcessMachineCapabilities();
            _probeProcessMachineCapabilities = false;
        }
    }

    bool inline SetDlls(PCManifestDllBlock dllBlock)
    {
        if (dllBlock == nullptr)
        {
            return false;
        }

        switch (dllBlock->StringCount)
        {
        case ManifestDllBlock::X86X64PathCount:
            SetDlls(
                dllBlock->GetDllString(ManifestDllBlock::DllX86Index),
                dllBlock->GetDllString(ManifestDllBlock::DllX64Index));
            return true;
        case ManifestDllBlock::X86X64Arm64PathCount:
            SetDlls(
                dllBlock->GetDllString(ManifestDllBlock::DllX86Index),
                dllBlock->GetDllString(ManifestDllBlock::DllX64Index),
                dllBlock->GetDllString(ManifestDllBlock::DllArm64Index));
            return true;
        default:
            return false;
        }
    }

    bool ShouldUseProcessArchitectureRouting(const ProcessMachineCapabilities& capabilities) const noexcept
    {
        return _dllPathCount == ManifestDllBlock::X86X64Arm64PathCount
            && !_dllArm64.empty()
            && capabilities.NativeMachine == IMAGE_FILE_MACHINE_ARM64
            && capabilities.SupportsProcessMachineTypeInfo;
    }

    bool ShouldUseProcessArchitectureRouting() const noexcept
    {
        return ShouldUseProcessArchitectureRouting(_processMachineCapabilities);
    }

    void inline SetAlwaysRemoteInjectFromWow64Process(bool alwaysRemoteInjectFromWow64Process) noexcept
    {
        _alwaysRemoteInjectFromWow64Process = alwaysRemoteInjectFromWow64Process;
    }

    // Set "other" handles. These are duplicated if needed.
    void SetHandles(uint32_t otherHandleCount, PHANDLE otherHandles);

    inline bool IsValid() const noexcept
    {
#ifdef _DEBUG
        assert(_tag == c_buildxlInjectorTag);
#endif
        return _tag == c_buildxlInjectorTag && _initialized;
    }

    // Getters
    HANDLE MapDirectory() const noexcept { return _mapDirectory.get(); }
    HANDLE RemoteInjectorPipe() const noexcept { return _remoteInjectorPipe.get(); }
    HANDLE ReportPipe() const noexcept { return _reportPipe.get(); }
    LPCBYTE Payload() const noexcept { return _payload.get(); }
    uint32_t PayloadSize() const noexcept { return _payloadSize; }
    uint32_t OtherHandleCount() const noexcept
    {
        ULARGE_INTEGER handleCount = {};
        handleCount.QuadPart = _otherHandles.size();
        assert(handleCount.HighPart == 0);
        return handleCount.LowPart;
    }
    const HANDLE *OtherHandles() const noexcept { return _otherHandles.data(); }
    bool IsInitialized() const noexcept { return _initialized; }

    // This method will inject the data stored in the object into the specified process.
    //   processHandle - the process to inject
    //   inheritedHandles - when true, all handles are inherited.
    //                      When false, none or only some handles
    //                      are inherited. The handles stored in
    //                      the object need to be duplicated.
    DWORD LocalInjectProcess(HANDLE processHandle, bool inheritedHandles);
    // This method will ask for the remote injection
    DWORD RemoteInjectProcess(HANDLE processHandle, bool inheritedHandles) const;

    // Do either local or remote injection, depending on bitness of the
    // injector and injectee processes.
    DWORD InjectProcess(HANDLE processHandle, DWORD processId, bool inheritedHandles);
    DWORD InjectProcess(DWORD processId);

    // No default constructor, no copies
    DetouredProcessInjector() = delete;
    DetouredProcessInjector(const DetouredProcessInjector &) = delete;
    DetouredProcessInjector& operator=(DetouredProcessInjector const &) = delete;
    DetouredProcessInjector(DetouredProcessInjector&&) = delete;
    DetouredProcessInjector& operator=(DetouredProcessInjector&&) = delete;

    // Convert a handle to uint64_t
    static inline uint64_t HandleToUint64(HANDLE value) noexcept
    {
        return value == INVALID_HANDLE_VALUE
            ? UINT64_MAX
            : reinterpret_cast<uintptr_t>(value);
    }

    inline void GetInjectionData(
        HANDLE processHandle,
        bool& isCurrent64BitProcess,
        bool& isCurrentWow64Process,
        bool& isProcessWow64,
        bool& needsRemoteInjection) noexcept
    {
        isCurrent64BitProcess = s_is64BitProcess;
        isCurrentWow64Process = s_isWow64Process;
        isProcessWow64 = isWow64Process(processHandle);
        needsRemoteInjection = NeedRemoteInjection(processHandle);
    }
};

DWORD WINAPI DetouredProcessInjector_Inject(
    DetouredProcessInjector* injector,
    DWORD pid,
    bool inheritedHandles);
