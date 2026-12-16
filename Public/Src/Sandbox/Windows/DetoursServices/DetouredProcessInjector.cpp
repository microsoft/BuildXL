// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#include "stdafx.h"
using namespace std;
#include "DetouredProcessInjector.h"
#include "DetoursHelpers.h"
#include "Detours.BuildXL.h"
#include "DeviceMap.h"
#include <iomanip>
#include "buildXL_mem.h"

// A flag that gets set for 64 bit processes
bool DetouredProcessInjector::s_is64BitProcess = sizeof(void *) == 8;

unsigned long g_injectionTimeoutInMinutes = 0;

// Address of the function that checks if a process is a Wow64 process. Not all
// versions of Windows have this function, so this value could be null. Casting
// from FARPROC causes warning, disable
#pragma warning( push )
#pragma warning( disable: 4191 ) // requiredSize is the result of a function call which may fail, but there is no other way to use that function
typedef BOOL(WINAPI *lp_IsWow64Process) (HANDLE, PBOOL);
static lp_IsWow64Process s_fnIsWow64Process =
    reinterpret_cast<lp_IsWow64Process>(GetProcAddress(GetModuleHandleW(L"kernel32"), "IsWow64Process"));
#pragma warning( pop )

// A flag that gets set if the current process is a Wow64 process
bool DetouredProcessInjector::s_isWow64Process =
    !DetouredProcessInjector::s_is64BitProcess && isWow64Process(GetCurrentProcess());

// Check if the given process is a Wow64 process
bool DetouredProcessInjector::isWow64Process(HANDLE processHandle) noexcept
{
    BOOL isWow64;
    return s_fnIsWow64Process != nullptr && s_fnIsWow64Process(processHandle, &isWow64) && isWow64;
}

// Initialize object with the payload wrapper that has the following data:
// uint32_t size - the size of the block
// uint32_t handleCount - the number of handles
// uint64_t handles - handles passed from the parent.
//                    There must be c_minHandleCount handles there.
// payload
bool DetouredProcessInjector::Init(LPCBYTE payloadWrapper, std::wstring& errorMessage, _Out_ LPCBYTE* payload, _Out_ uint32_t& payloadSize)
{
    errorMessage = L"";
    *payload = nullptr;
    payloadSize = 0;

    if (payloadWrapper == nullptr)
    {
        errorMessage = L"Payload is null";
        return false;
    }

    LockGuard lock(_injectorLock);

    // Each object can be initialized only once.
    if (_initialized)
    {
        return true;
    }

    const uint32_t *data = reinterpret_cast<const uint32_t *>(payloadWrapper);
    uint32_t size = *data;
    data++;

    // The data must at least contain the size, handle count, and the
    // minimum number of handles.
    if (!(size >= 2 * sizeof(uint32_t) + c_minHandleCount * sizeof(uint64_t))) 
    {
        errorMessage = L"Payload has incorrect size: ";
        errorMessage += std::to_wstring(size);

        return false;
    }

    assert(size >= 2 * sizeof(uint32_t) + c_minHandleCount * sizeof(uint64_t));
    size -= 2 * sizeof(uint32_t);

    // Copy known handles
    uint32_t handleCount = *data;
    data++;

    if (!(handleCount >= c_minHandleCount && size >= handleCount * sizeof(uint64_t)))
    {
        errorMessage = L"Payload has incorrect handle count or size: (handleCount: ";
        errorMessage += std::to_wstring(handleCount);
        errorMessage += L", size: ";
        errorMessage += std::to_wstring(size);
        errorMessage += L")";

        return false;
    }

    assert(handleCount >= c_minHandleCount && size >= handleCount * sizeof(uint64_t));
    const uint64_t *handles = reinterpret_cast<const uint64_t *>(data);

    // Compute the size remaining after the handles are copied
    size -= handleCount * sizeof(uint64_t);
    _mapDirectory.reset(Uint64ToHandle(*handles++));
    _remoteInjectorPipe.reset(Uint64ToHandle(*handles++));
    _reportPipe.reset(Uint64ToHandle(*handles++));

    handleCount -= c_minHandleCount;

    // Copy other handles
    if (handleCount == 0)
    {
        _otherHandles.clear();
    }
    else {
        while (handleCount--)
        {
            _otherHandles.push_back(Uint64ToHandle(*handles++));
        }
    }

    // Copy payload immediately only if this process is not WOW64 process.
    if (!s_isWow64Process)
    {
        _payloadSize = size;

        if (size == 0)
        {
            _payload = nullptr;
        }
        else
        {
            _payload = make_unique<unsigned char[]>(size);
            memcpy_s(_payload.get(), size, handles, size);
        }

        *payload = _payload.get();
        payloadSize = _payloadSize;
    }
    else
    {
        *payload = (LPCBYTE)handles;
        payloadSize = size;
    }

    _initialized = true;
    return true;
}

// Initialize object based on the explicit data. Note that the mapDirectory handle
// is not provided -- it's global to the process.
void DetouredProcessInjector::Init(
    HANDLE remoteInterjectorPipe,
    HANDLE reportPipe,
    uint32_t payloadSize,
    LPCBYTE payload,
    uint32_t otherHandleCount,
    PHANDLE otherHandles)
{
    LockGuard lock(_injectorLock);

    // Each object can be initialized only once.
    if (_initialized)
    {
        return;
    }

    _mapDirectory.duplicate(CurrentMappingHandle());
    _remoteInjectorPipe.duplicate(remoteInterjectorPipe);
    _reportPipe.duplicate(reportPipe);
    _payloadSize = payloadSize;
    if (payloadSize == 0)
    {
        _payload = nullptr;
    }
    else {
        _payload = make_unique<unsigned char[]>(payloadSize);
        memcpy_s(_payload.get(), payloadSize, payload, payloadSize);
    }

    SetHandles(otherHandleCount, otherHandles);
    _initialized = true;
}

void DetouredProcessInjector::SetPayload(LPCBYTE payload, uint32_t payloadSize)
{
    if (_payload.get() != nullptr)
    {
        // Payload can be set only once.
        return;
    }

    if (s_isWow64Process && (_alwaysRemoteInjectFromWow64Process || _mapDirectory.isValid()))
    {
        // If this is a WOW64 process, don't set the payload if injection is always set to be remote or if there is map directory.
        // In such cases the injection will be done remotely by the DetouredProcessInjector created by BuildXL.
        _payloadSize = 0;
        _payload = nullptr;
        return;
    }

    _payloadSize = payloadSize;

    if (payloadSize == 0)
    {
        _payload = nullptr;
    }
    else
    {
        _payload = make_unique<unsigned char[]>(payloadSize);
        memcpy_s(_payload.get(), payloadSize, payload, payloadSize);
    }
}


void DetouredProcessInjector::SetHandles(uint32_t otherHandleCount, PHANDLE otherHandles)
{
    if (otherHandleCount == 0)
    {
        _otherHandles.clear();
    }
    else {
        _otherHandles.assign(otherHandles, otherHandles + otherHandleCount);
    }
}

DWORD DetouredProcessInjector::LocalInjectProcess(HANDLE processHandle, bool inheritedHandles)
{
    LockGuard lock(_injectorLock);

    // Install detours
    LPCSTR dll = isWow64Process(processHandle) ? _dllX86.data() : _dllX64.data();
    if (!DetourUpdateProcessWithDll(processHandle, &dll, 1))
    {
        DWORD err = GetLastError();
#if defined(BUILDXL_DETOURS_PINNED_PUBLIC)
        // Public Detours can return FALSE without setting last-error; never report injection success.
        // The BuildXL fork keeps its original result, a documented default-generation known issue.
        if (err == ERROR_SUCCESS)
        {
            err = ERROR_INTERNAL_ERROR;
        }
#endif
        Dbg(L"DetouredProcessInjector::LocalInjectProcess: Failed to inject %S from %s process into %s process (error code: 0x%08x)",
              dll, s_isWow64Process ? L"WOW64" : L"Native", isWow64Process(processHandle) ? L"WOW64" : L"Native", (int)err);
        return err;
    }

    return CompleteLocalInjectProcess(processHandle, inheritedHandles);
}

DWORD DetouredProcessInjector::LocalInjectProcess(
    HANDLE processHandle,
    bool inheritedHandles,
    LPCSTR dll,
    HMODULE imageBase,
    WORD targetMachine)
{
#if defined(BUILDXL_DETOURS_PINNED_PUBLIC)
    LockGuard lock(_injectorLock);

    if (!BuildXLDetourUpdateProcessWithDllEx(
            processHandle,
            imageBase,
            targetMachine,
            &dll,
            1))
    {
        DWORD err = GetLastError();
        if (err == ERROR_SUCCESS)
        {
            err = ERROR_INTERNAL_ERROR;
        }
        Dbg(
            L"DetouredProcessInjector::LocalInjectProcess: Failed to inject classified payload %S (error code: 0x%08x)",
            dll,
            (int)err);
        return err;
    }

    return CompleteLocalInjectProcess(processHandle, inheritedHandles);
#elif defined(BUILDXL_DETOURS_BUILD_XL_FORK)
    UNREFERENCED_PARAMETER(processHandle);
    UNREFERENCED_PARAMETER(inheritedHandles);
    UNREFERENCED_PARAMETER(dll);
    UNREFERENCED_PARAMETER(imageBase);
    UNREFERENCED_PARAMETER(targetMachine);
    return ERROR_NOT_SUPPORTED;
#else
#error BUILDXL_DETOURS_PINNED_PUBLIC or BUILDXL_DETOURS_BUILD_XL_FORK must be defined.
#endif
}

DWORD DetouredProcessInjector::CompleteLocalInjectProcess(
    HANDLE processHandle,
    bool inheritedHandles)
{
    if (_mapDirectory.isValid() && !ApplyMapping(processHandle, _mapDirectory.get()))
    {
        DWORD err = GetLastError();
        Dbg(L"DetouredProcessInjector::LocalInjectProcess: Failed to apply mapping handle %d from %s to %s process (error code: 0x%08x)",
            (uint32_t)((intptr_t)_mapDirectory.get() & UINT32_MAX),
            s_isWow64Process ? L"WOW64" : L"Native",
            isWow64Process(processHandle) ? L"WOW64" : L"Native", (int)err);
        return err;
    }

    // Allocate space for the payload wrapper.
    uint32_t size = WrapperSize();
    std::unique_ptr<unsigned char[]> payloadWrapper = make_unique<unsigned char[]>(size);

    // Write sizes
    uint32_t *sizes = reinterpret_cast<uint32_t *>(payloadWrapper.get());
    *sizes++ = size;
    *sizes++ = static_cast<uint32_t>(c_minHandleCount + _otherHandles.size());

    // Write handles
    uint64_t *handles = reinterpret_cast<uint64_t *>(sizes);
    *handles++ = inheritedHandles ? HandleToUint64(_mapDirectory.get()) : DuplicateHandleToUint64(processHandle, _mapDirectory.get());
    *handles++ = inheritedHandles ? HandleToUint64(_remoteInjectorPipe.get()) : DuplicateHandleToUint64(processHandle, _remoteInjectorPipe.get());
    *handles++ = inheritedHandles ? HandleToUint64(_reportPipe.get()) : DuplicateHandleToUint64(processHandle, _reportPipe.get());

    if (!_otherHandles.empty())
    {
        for (auto i : _otherHandles)
        {
            *handles++ = inheritedHandles ? HandleToUint64(i) : DuplicateHandleToUint64(processHandle, i);
        }
    }

    // Copy payload
    errno_t memcpyerror = memcpy_s(handles, _payloadSize, _payload.get(), _payloadSize);
    if (memcpyerror != 0)
    {
        Dbg(L"DetouredProcessInjector::LocalInjectProcess: Failed to do memcpy (error code: 0x%08x)", (int)memcpyerror);
        return ERROR_PARTIAL_COPY;
    }

    if (!DetourCopyPayloadToProcess(processHandle, _payloadGuid, payloadWrapper.get(), size))
    {
        DWORD err = GetLastError();
        Dbg(L"DetouredProcessInjector::LocalInjectProcess: Failed to copy payload to process (error code: 0x%08x)", (int)err);
        return err;
    }

    return ERROR_SUCCESS;
}

DWORD DetouredProcessInjector::RemoteInjectProcess(HANDLE processHandle, bool inheritedHandles) const
{
    DWORD processId = GetProcessId(processHandle);

    if (processId == 0)
    {
        DWORD err = GetLastError();
        Dbg(L"DetouredProcessInjector::RemoteInjectProcess: Failed to get process id for a process: 0x%08x", (int)err);
        return err;
    }

    if (!_remoteInjectorPipe.isValid())
    {
        Dbg(L"DetouredProcessInjector::RemoteInjectProcess: Override pipe is invalid, process will not be injected");
        return ERROR_INVALID_FUNCTION;
    }

    LARGE_INTEGER counter = { { 0 } };
    long long unsigned timeValue = QueryPerformanceCounter(&counter) ? counter.QuadPart : GetTickCount64();

    // CODESYNC: Public/Src/Engine/Processes/Internal/ProcessTreeContext.cs
    // The event name is 'Global\wwwwwwww-xxxxxxxx-yyyyyyyy-z', where:
    // wwwwwwww         - child process id
    // xxxxxxxx         - current process id
    // yyyyyyyyyyyyyyyy - timer part
    // z                - since we need two events -- success ends with S and failure ends with F.
    // The length of the result is 7 characters for the head (Global\),
    // 8 hex digits for the child process id,
    // 8 hex digits for the current process id,
    // 16 hex digits for the tick count,
    // one character for F OR S,
    // and three characters for the dashes.
    // And the null character makes 7 + 8 + 1 + 8 + 1 + 16 + 1 + 1 + 1 = 44.
    wchar_t nameSuccess[44];

    int retPrintf = swprintf_s(nameSuccess, 44, L"Global\\%08lx-%08lx-%016llx-S", processId, GetCurrentProcessId(), timeValue);
    UNREFERENCED_PARAMETER(retPrintf);
    assert(retPrintf != -1);

    wchar_t nameFailure[44];
    wcscpy_s(nameFailure, 44, nameSuccess);
    nameFailure[33] = L'F';
    
    // The remote injection request contains:
    // - the success event name (44 characters)
    // - the failure event name (44 characters)
    // - True when inherited handles, False otherwise (5 character)
    // - process id as a hex number (8 characters)
    // The fields are separated by commas and terminated (<eventSuccess>,<eventFailure>,<True/False>,<processID>\r\n),
    // making the total length 44+1+44+1+5+1+8+4=108 characters with the terminating null.
    wchar_t request[108];
    int charsWritten = swprintf_s(request, 108, L"%s,%s,%s,%08lx\r\n", nameSuccess, nameFailure, inheritedHandles ? L"True" : L"False", processId);

    assert(charsWritten != -1);

    SECURITY_ATTRIBUTES sa;
    SECURITY_DESCRIPTOR sd;
    LPSECURITY_ATTRIBUTES lpSecurityAttributes = nullptr;

    // Create a permissive security descriptor.
    if (InitializeSecurityDescriptor(&sd, SECURITY_DESCRIPTOR_REVISION)
        // Set a null DACL, which allows access to everyone.
        && SetSecurityDescriptorDacl(&sd, TRUE, nullptr, FALSE)) // CodeQL [SM02987] This permissive security descriptor is to allow the remote injector to see the events although it runs in different security contexts.
    {
        sa.nLength = sizeof(SECURITY_ATTRIBUTES);
        sa.lpSecurityDescriptor = &sd;
        sa.bInheritHandle = FALSE;
        lpSecurityAttributes = &sa;
    }

    // Create the event
    unique_handle<> eventSuccess(CreateEventW(lpSecurityAttributes, FALSE, FALSE, nameSuccess));
    if (!eventSuccess.isValid())
    {
        DWORD err = GetLastError();
        Dbg(L"DetouredProcessInjector::RemoteInjectProcess: Failed creating event %s (error code: 0x%08x)", nameSuccess, (int)err);
        return err;
    }

    unique_handle<> eventFailure(CreateEventW(lpSecurityAttributes, FALSE, FALSE, nameFailure));
    if (!eventFailure.isValid())
    {
        DWORD err = GetLastError();
        Dbg(L"DetouredProcessInjector::RemoteInjectProcess: Failed creating event %s (error code: 0x%08x)", nameFailure, (int)err);
        return err;
    }

    // Send it
    //
    // write to report stream
    //
    OVERLAPPED overlapped;
    ZeroMemory(&overlapped, sizeof(OVERLAPPED));
    overlapped.Offset = 0xFFFFFFFF;
    overlapped.OffsetHigh = 0xFFFFFFFF;
    DWORD bytesWritten;

    if (!WriteFile(_remoteInjectorPipe.get(), request, charsWritten * sizeof(wchar_t), &bytesWritten, &overlapped))
    {
        DWORD error = GetLastError();
        std::wstring errorMsg = DebugStringFormat(L"DetouredProcessInjector::RemoteInjectProcess: Failed to write to pipe for requesting process injection for process id %d (error code: 0x%08x)", (int)processId, (int)error);
        Dbg(errorMsg.c_str());
        HandleDetoursInjectionAndCommunicationErrors(DETOURS_PIPE_WRITE_ERROR_3, errorMsg.c_str(), DETOURS_WINDOWS_LOG_MESSAGE_3);
        return error;
    }

    // Wait for any of the events to fire.
    // Note that we only use these events to tell if the remote injection succeeded or failed, i.e., we do not get the error code from the failed injection.
    // Treatments for error codes that can affect the injection behavior must be implemented in the remote injector. For example, if an injection failed due to
    // partial copy, the remote injector must retry the injection.
    HANDLE events[2] = { eventSuccess.get(), eventFailure.get() };

    // If for some reason there is no timeout passed using the FileAccessManifest, set it to 3 min.
    // If the machine is busy it can potentially take up to 3 minutes (maybe longer in other rare cases) for remote injection.
    // CODESYNC: Defaults.ProcessInjectionTimeoutInMinutes in Public/Src/Utilities/Utilities.Core/Defaults.cs
    g_injectionTimeoutInMinutes = 3;

    ULONGLONG startWait = GetTickCount64();
    DWORD result = WaitForMultipleObjects(2, events, FALSE, g_injectionTimeoutInMinutes * 60000); // Convert to ms.
    ULONGLONG endWait = GetTickCount64();
    if (((endWait - startWait) / 60000) > (g_injectionTimeoutInMinutes - 1))
    {
        Dbg(L"DetouredProcessInjector::RemoteInjectProcess: Wait time > %d min. - %d min.", g_injectionTimeoutInMinutes, (int)((endWait - startWait) / 60000));
    }

    if (result == WAIT_TIMEOUT)
    {
        Dbg(L"DetouredProcessInjector::RemoteInjectProcess: Timeout requesting process injection for process id %d", (int)processId);
    }
    else if (result == WAIT_OBJECT_0 + 1)
    {
        Dbg(L"DetouredProcessInjector::RemoteInjectProcess: Remote injection failed for process id %d", (int)processId);

        // Unfortunately, we only use events to tell if the remote injection succeeded or failed, i.e., we do not get the error code from the failed injection.
        result = ERROR_INVALID_FUNCTION;
    }
    else if (result != WAIT_OBJECT_0)
    {
        Dbg(L"DetouredProcessInjector::RemoteInjectProcess: Failed waiting for request for process injection for process id %d, wait result: 0x%08x", (int)processId, (int)result);
    }
    else
    {
        return ERROR_SUCCESS;
    }

    return result;
}

DetouredProcessInjector *WINAPI DetouredProcessInjector_CreateWithArchitecturePaths(const GUID &payloadGuid,
    HANDLE remoteInterjectorPipe, HANDLE reportPipe,
    LPCSTR dllX86, LPCSTR dllX64, LPCSTR dllArm64,
    uint32_t payloadSize, const unsigned char *payload)
{
    DetouredProcessInjector *injector = new DetouredProcessInjector(payloadGuid);
    injector->Init(remoteInterjectorPipe, reportPipe, payloadSize, payload, 0, nullptr);
    injector->SetDlls(dllX86, dllX64, dllArm64);
    return injector;
}

DetouredProcessInjector *WINAPI DetouredProcessInjector_Create(const GUID &payloadGuid,
    HANDLE remoteInterjectorPipe, HANDLE reportPipe,
    LPCSTR dllX86, LPCSTR dllX64,
    uint32_t payloadSize, const unsigned char *payload)
{
    return DetouredProcessInjector_CreateWithArchitecturePaths(
        payloadGuid,
        remoteInterjectorPipe,
        reportPipe,
        dllX86,
        dllX64,
        "",
        payloadSize,
        payload);
}

void WINAPI DetouredProcessInjector_Destroy(DetouredProcessInjector *injector)
{
    if (injector != nullptr && injector->IsValid())
    {
        delete injector;
    }
    else {
        Dbg(L"DetouredProcessInjector_Destroy: Injector is not valid");
    }
}
