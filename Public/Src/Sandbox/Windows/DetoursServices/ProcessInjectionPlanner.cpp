// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"

#include "ProcessInjectionPlanner.h"

// Separates injection-route policy from OS operations so DetouredProcessInjectorPolicy and native tests use the same decisions.

namespace
{
    constexpr ProcessArchitecture RequiredPayload(
        ProcessArchitecture targetArchitecture) noexcept
    {
        return targetArchitecture == ProcessArchitecture::Arm64Ec
            ? ProcessArchitecture::X64
            : targetArchitecture;
    }

    constexpr bool CanInjectLocally(
        ProcessArchitecture injectorArchitecture,
        ProcessArchitecture targetArchitecture) noexcept
    {
        switch (injectorArchitecture)
        {
        case ProcessArchitecture::X86:
            return targetArchitecture == ProcessArchitecture::X86;
        case ProcessArchitecture::X64:
        case ProcessArchitecture::Arm64Ec:
            return targetArchitecture == ProcessArchitecture::X86
                || targetArchitecture == ProcessArchitecture::X64
                || targetArchitecture == ProcessArchitecture::Arm64
                || targetArchitecture == ProcessArchitecture::Arm64Ec;
        case ProcessArchitecture::Arm64:
            return targetArchitecture == ProcessArchitecture::Arm64;
        case ProcessArchitecture::Unsupported:
            return false;
        }

        return false;
    }

    constexpr ProcessInjectionPlan Reject(
        ProcessArchitecture targetArchitecture,
        DWORD error) noexcept
    {
        ProcessInjectionPlan plan = {};
        plan.RequiredPayload = RequiredPayload(targetArchitecture);
        plan.Error = error;
        return plan;
    }
}

ProcessInjectionPlan PlanProcessInjection(
    const ProcessInjectionCapabilities& capabilities,
    ProcessArchitecture targetArchitecture) noexcept
{
    if (capabilities.InjectorArchitecture == ProcessArchitecture::Unsupported
        || targetArchitecture == ProcessArchitecture::Unsupported)
    {
        return Reject(targetArchitecture, ERROR_NOT_SUPPORTED);
    }

    const ProcessArchitecture requiredPayload =
        RequiredPayload(targetArchitecture);
    if (!capabilities.Payloads.IsAvailable(requiredPayload))
    {
        return Reject(targetArchitecture, ERROR_MOD_NOT_FOUND);
    }

    const bool canInjectLocally = CanInjectLocally(
        capabilities.InjectorArchitecture,
        targetArchitecture);
    const bool mappingRequiresRemoteInjection =
        capabilities.HasMappingHandle
        && !capabilities.CanApplyMappingLocally;
    const bool requiresRemoteInjection =
        capabilities.ForceRemoteInjection
        || mappingRequiresRemoteInjection
        || !canInjectLocally;

    ProcessInjectionPlan plan = {};
    plan.RequiredPayload = requiredPayload;

    if (!requiresRemoteInjection)
    {
        plan.Route = ProcessInjectionRoute::Local;
        return plan;
    }

    if (!capabilities.CanUseRemoteInjector)
    {
        return Reject(targetArchitecture, ERROR_INVALID_FUNCTION);
    }

    plan.Route = ProcessInjectionRoute::Remote;
    return plan;
}
