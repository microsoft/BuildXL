// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <DetouredProcessInjector.h>

#include "DetouredProcessInjectorTestStubs.h"
#include "Detours.BuildXL.h"

namespace
{
    DetouredProcessInjectorTestStubs::LocalInjectionCall s_localInjectionCall;
    DetouredProcessInjectorTestStubs::DiagnosticCall s_diagnosticCall;
}

void DetouredProcessInjectorTestStubs::ResetLocalInjectionCall() noexcept
{
    s_localInjectionCall = {};
}

const DetouredProcessInjectorTestStubs::LocalInjectionCall&
DetouredProcessInjectorTestStubs::GetLocalInjectionCall() noexcept
{
    return s_localInjectionCall;
}

DetouredProcessInjectorTestStubs::DiagnosticCall&
DetouredProcessInjectorTestStubs::ResetDiagnosticCall(BOOL enabled) noexcept
{
    s_diagnosticCall = {};
    s_diagnosticCall.ProviderIsEnabled = enabled;
    return s_diagnosticCall;
}

const DetouredProcessInjectorTestStubs::DiagnosticCall&
DetouredProcessInjectorTestStubs::GetDiagnosticCall() noexcept
{
    return s_diagnosticCall;
}

void _fail_assert() noexcept
{
    RaiseFailFastException(nullptr, nullptr, FAIL_FAST_GENERATE_EXCEPTION_ADDRESS);
}

// The native unit-test executable does not link the OS-heavy injector implementation.
// These definitions expose execution routes and classified-local arguments to dispatcher tests.
bool DetouredProcessInjector::s_isWow64Process = false;

HANDLE g_reportFileHandle = INVALID_HANDLE_VALUE;

#pragma warning(push)
#pragma warning(disable: 26440)
void Dbg(PCWSTR, ...)
{
}

void DebuggerOutputDebugString(PCWSTR message, bool shouldBreak)
{
    ++s_diagnosticCall.DebugCalls;
    s_diagnosticCall.DebugMessage = message;
    s_diagnosticCall.ShouldBreak = shouldBreak;
    SetLastError(ERROR_INVALID_DATA);
}

ULONG WINAPI BuildXLDetourTraceInitialize()
{
    s_diagnosticCall.IncomingLastError = GetLastError();
    ++s_diagnosticCall.InitializeCalls;
    SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return s_diagnosticCall.RegistrationError;
}

BOOL WINAPI BuildXLDetourTraceEnabled(UCHAR)
{
    ++s_diagnosticCall.EnabledCalls;
    SetLastError(ERROR_INVALID_HANDLE);
    return s_diagnosticCall.ProviderIsEnabled;
}

ULONG WINAPI BuildXLDetourTraceMessage(UCHAR level, PCWSTR message)
{
    ++s_diagnosticCall.WriteCalls;
    if (s_diagnosticCall.WriteCalls == 1)
    {
        s_diagnosticCall.FirstWriteLevel = level;
        s_diagnosticCall.FirstMessage = message;
    }

    s_diagnosticCall.WriteLevel = level;
    s_diagnosticCall.Message = message;
    SetLastError(ERROR_INVALID_DATA);
    return s_diagnosticCall.WriteCalls == 1
        ? s_diagnosticCall.WriteResult
        : s_diagnosticCall.FailureWriteResult;
}

void DetouredProcessInjector::Init(
    HANDLE,
    HANDLE,
    uint32_t,
    LPCBYTE,
    uint32_t,
    PHANDLE)
{
    _initialized = true;
}

bool DetouredProcessInjector::isWow64Process(HANDLE) noexcept
{
    return false;
}

DWORD DetouredProcessInjector::LocalInjectProcess(HANDLE, bool)
{
    return ERROR_INVALID_FUNCTION;
}

DWORD DetouredProcessInjector::LocalInjectProcess(
    HANDLE processHandle,
    bool inheritedHandles,
    LPCSTR dll,
    HMODULE imageBase,
    WORD targetMachine)
{
    s_localInjectionCall.ProcessHandle = processHandle;
    s_localInjectionCall.InheritedHandles = inheritedHandles;
    s_localInjectionCall.HasDllArgument = dll != nullptr;
    s_localInjectionCall.DllPath = dll != nullptr ? dll : "";
    s_localInjectionCall.ImageBase = imageBase;
    s_localInjectionCall.TargetMachine = targetMachine;
    ++s_localInjectionCall.CallCount;
    return ERROR_BAD_EXE_FORMAT;
}

DWORD DetouredProcessInjector::RemoteInjectProcess(HANDLE, bool) const
{
    return ERROR_RETRY;
}
#pragma warning(pop)
