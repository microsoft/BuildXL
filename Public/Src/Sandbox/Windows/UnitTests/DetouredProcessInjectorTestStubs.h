// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <Windows.h>

#include <cstddef>
#include <string>

namespace DetouredProcessInjectorTestStubs
{
    /// Captures the local injection arguments instead of mutating a child in native policy tests.
    struct LocalInjectionCall
    {
        HANDLE ProcessHandle = nullptr;
        bool InheritedHandles = false;
        bool HasDllArgument = false;
        std::string DllPath;
        HMODULE ImageBase = nullptr;
        WORD TargetMachine = IMAGE_FILE_MACHINE_UNKNOWN;
        size_t CallCount = 0;
    };

    /// Configurable trace results and recorded calls used by injector diagnostic assertions.
    struct DiagnosticCall
    {
        BOOL ProviderIsEnabled = FALSE;
        ULONG RegistrationError = ERROR_SUCCESS;
        ULONG WriteResult = ERROR_SUCCESS;
        ULONG FailureWriteResult = ERROR_SUCCESS;
        DWORD IncomingLastError = ERROR_SUCCESS;
        size_t InitializeCalls = 0;
        size_t EnabledCalls = 0;
        size_t WriteCalls = 0;
        size_t DebugCalls = 0;
        UCHAR WriteLevel = 0;
        UCHAR FirstWriteLevel = 0;
        bool ShouldBreak = true;
        std::wstring Message;
        std::wstring FirstMessage;
        std::wstring DebugMessage;
    };

    /// Clears the recorded local call before the next test operation.
    void ResetLocalInjectionCall() noexcept;
    const LocalInjectionCall& GetLocalInjectionCall() noexcept;
    /// Resets recorded diagnostic calls and sets provider enablement; returns mutable callback configuration.
    DiagnosticCall& ResetDiagnosticCall(BOOL enabled = FALSE) noexcept;
    const DiagnosticCall& GetDiagnosticCall() noexcept;
}
