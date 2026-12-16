// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include "ProcessArchitecture.h"

#include "DetoursTestApi.h"

/// Whether the injector rejects the request, injects locally or delegates to its broker.
enum class ProcessInjectionRoute
{
    Rejected = 0,
    Local,
    Remote,
};

/// Flags indicating which ISA-specific payload paths are configured; the planner rejects a missing required payload.
struct ProcessPayloadAvailability
{
    bool X86 = false;
    bool X64 = false;
    bool Arm64 = false;

    constexpr bool IsAvailable(ProcessArchitecture architecture) const noexcept
    {
        switch (architecture)
        {
        case ProcessArchitecture::X86:
            return X86;
        case ProcessArchitecture::X64:
            return X64;
        case ProcessArchitecture::Arm64:
            return Arm64;
        case ProcessArchitecture::Arm64Ec:
            return X64;
        case ProcessArchitecture::Unsupported:
            return false;
        }

        return false;
    }
};

/// Injector ISA, payload and mapping/broker constraints supplied by DetouredProcessInjectorPolicy.
struct ProcessInjectionCapabilities
{
    ProcessArchitecture InjectorArchitecture =
        ProcessArchitecture::Unsupported;
    ProcessPayloadAvailability Payloads;
    bool ForceRemoteInjection = false;
    bool HasMappingHandle = false;
    bool CanApplyMappingLocally = false;
    bool CanUseRemoteInjector = false;
};

/// Selected route and payload identity, or a Win32 error explaining rejection.
struct ProcessInjectionPlan
{
    ProcessInjectionRoute Route = ProcessInjectionRoute::Rejected;
    ProcessArchitecture RequiredPayload =
        ProcessArchitecture::Unsupported;
    DWORD Error = ERROR_SUCCESS;
};

/// Chooses a route without changing the process; missing payloads, unsupported identities or unavailable required brokers reject the plan.
BUILDXL_DETOURS_TEST_API
ProcessInjectionPlan PlanProcessInjection(
    const ProcessInjectionCapabilities& capabilities,
    ProcessArchitecture targetArchitecture) noexcept;
