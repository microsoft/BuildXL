// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <DetouredProcessInjector.h>
#include <ProcessInjectionPlanner.h>

/// Friend access used by native tests to exercise the real injector's private policy with controlled capabilities.
class DetouredProcessInjectorTestability
{
public:
    /// Returns the injector-owned payload path selected for the given architecture, or an empty string for Unsupported.
    static LPCSTR PayloadPath(
        const DetouredProcessInjector& injector,
        ProcessArchitecture architecture) noexcept
    {
        return injector.PayloadPath(architecture);
    }

    /// Captures the actual injector's payload, mapping and broker capabilities for test assertions.
    static ProcessInjectionCapabilities GetProcessInjectionCapabilities(
        const DetouredProcessInjector& injector) noexcept
    {
        return injector.GetProcessInjectionCapabilities();
    }

    /// Runs production injection policy with explicit test capabilities and returns the Win32 outcome.
    static DWORD InjectProcess(
        DetouredProcessInjector& injector,
        HANDLE processHandle,
        DWORD processId,
        bool inheritedHandles,
        const ProcessInjectionCapabilities& injectionCapabilities)
    {
        return injector.InjectProcess(
            processHandle,
            processId,
            inheritedHandles,
            injectionCapabilities);
    }
};
