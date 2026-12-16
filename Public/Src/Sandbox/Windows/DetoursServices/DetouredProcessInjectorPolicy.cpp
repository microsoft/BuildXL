// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"

#include "DetouredProcessInjector.h"
#include "ProcessInjectionDiagnostics.h"
#include "ProcessInjectionPlanner.h"
#include "ProcessPayloadValidator.h"
#include "globals.h"

// Implements DetouredProcessInjector's classification/validation/planning flow, retaining the legacy path when architecture routing is disabled.

namespace
{
    void EmitEligibleProcessInjectionDiagnostic(const ProcessInjectionDiagnosticRecord& diagnostic)
    {
        EmitProcessInjectionDiagnostic(
            true, diagnostic, BuildXLDetourTraceInitialize, BuildXLDetourTraceEnabled,
            GetProcessArchitecture, FormatProcessInjectionDiagnostic, BuildXLDetourTraceMessage,
            DebuggerOutputDebugString);
    }
}

ProcessInjectionCapabilities
DetouredProcessInjector::GetProcessInjectionCapabilities() const noexcept
{
    ProcessInjectionCapabilities capabilities = {};
#if defined(_M_ARM64)
    capabilities.InjectorArchitecture = ProcessArchitecture::Arm64;
    capabilities.CanApplyMappingLocally = false;
#elif defined(_WIN64)
    capabilities.InjectorArchitecture = ProcessArchitecture::X64;
    capabilities.CanApplyMappingLocally = true;
#else
    capabilities.InjectorArchitecture = ProcessArchitecture::X86;
    capabilities.ForceRemoteInjection =
        _alwaysRemoteInjectFromWow64Process;
    capabilities.CanApplyMappingLocally = false;
#endif
    capabilities.Payloads.X86 = !_dllX86.empty();
    capabilities.Payloads.X64 = !_dllX64.empty();
    capabilities.Payloads.Arm64 = !_dllArm64.empty();
    capabilities.HasMappingHandle = _mapDirectory.isValid();
    capabilities.CanUseRemoteInjector = _remoteInjectorPipe.isValid();
    return capabilities;
}

DWORD DetouredProcessInjector::InjectProcess(
    HANDLE processHandle,
    DWORD processId,
    bool inheritedHandles)
{
    return InjectProcess(
        processHandle,
        processId,
        inheritedHandles,
        GetProcessInjectionCapabilities());
}

DWORD DetouredProcessInjector::InjectProcess(
    HANDLE processHandle,
    DWORD processId,
    bool inheritedHandles,
    const ProcessInjectionCapabilities& injectionCapabilities)
{
    if (ShouldUseProcessArchitectureRouting())
    {
        ProcessInjectionDiagnosticRecord diagnostic = {};
        diagnostic.Host = _processMachineCapabilities;
        diagnostic.InjectorRole = injectionCapabilities.InjectorArchitecture;
        diagnostic.ChildPid = processId;
        const auto finish = [&diagnostic](ProcessInjectionDiagnosticStage stage, DWORD result)
        {
            diagnostic.Stage = stage;
            diagnostic.Error = result;
            EmitEligibleProcessInjectionDiagnostic(diagnostic);
            return result;
        };

        if (injectionCapabilities.InjectorArchitecture == ProcessArchitecture::X86
            && !isWow64Process(processHandle))
        {
            // The x64 broker owns wider-child classification and payload validation.
            diagnostic.DeferredToBroker = true;
            return finish(ProcessInjectionDiagnosticStage::BrokerDeferral, injectionCapabilities.CanUseRemoteInjector
                ? RemoteInjectProcess(processHandle, inheritedHandles)
                : ERROR_INVALID_FUNCTION);
        }

        const ProcessArchitectureResult classification =
            GetProcessArchitecture(processHandle);
        diagnostic.Child = &classification;
        if (classification.Status
            != ProcessArchitectureDetectionStatus::Succeeded)
        {
            return finish(ProcessInjectionDiagnosticStage::Classification, classification.Error);
        }

        diagnostic.PayloadRole = classification.Architecture;
        diagnostic.PayloadPath = PayloadPath(classification.Architecture);
        const ProcessInjectionPlan plan =
            PlanProcessInjection(
                injectionCapabilities,
                classification.Architecture);
        diagnostic.Plan = &plan;
        if (plan.Route == ProcessInjectionRoute::Rejected)
        {
            return finish(ProcessInjectionDiagnosticStage::Planning, plan.Error);
        }

        // Only a local route validates here: the broker's InjectProcess(pid) classifies the child and
        // validates its own payload before changing it.
        if (plan.Route == ProcessInjectionRoute::Remote)
        {
            return finish(
                ProcessInjectionDiagnosticStage::Injection,
                RemoteInjectProcess(processHandle, inheritedHandles));
        }

        const ProcessPayloadValidationResult validation =
            ValidateProcessPayload(
                diagnostic.PayloadPath,
                classification.Architecture);
        diagnostic.Validation = &validation;
        if (validation.Status
            != ProcessPayloadValidationStatus::Succeeded)
        {
            return finish(ProcessInjectionDiagnosticStage::PayloadValidation, validation.Error);
        }

        return finish(
            ProcessInjectionDiagnosticStage::Injection,
            LocalInjectProcess(
                processHandle,
                inheritedHandles,
                diagnostic.PayloadPath,
                classification.ImageBase,
                classification.Evidence.ProcessMachine));
    }

    return NeedRemoteInjection(processHandle)
        ? RemoteInjectProcess(processHandle, inheritedHandles)
        : LocalInjectProcess(processHandle, inheritedHandles);
}

DWORD DetouredProcessInjector::InjectProcess(DWORD processId)
{
    unique_handle<nullptr> processHandle(OpenProcess(PROCESS_ALL_ACCESS, FALSE, processId));
    if (!processHandle.isValid())
    {
        const DWORD error = GetLastError();
        Dbg(L"DetouredProcessInjector_Inject: Process handle is not valid");
        if (ShouldUseProcessArchitectureRouting())
        {
            ProcessInjectionDiagnosticRecord diagnostic = {};
            diagnostic.Host = _processMachineCapabilities;
            diagnostic.InjectorRole = GetProcessInjectionCapabilities().InjectorArchitecture;
            diagnostic.ChildPid = processId;
            diagnostic.Stage = ProcessInjectionDiagnosticStage::ProcessOpen;
            diagnostic.Error = error;
            SetLastError(error);
            EmitEligibleProcessInjectionDiagnostic(diagnostic);
            return error;
        }

        return GetLastError();
    }

    return InjectProcess(processHandle.get(), processId, false);
}

DWORD WINAPI DetouredProcessInjector_Inject(DetouredProcessInjector *injector, DWORD pid, bool)
{
    if (injector == nullptr)
    {
        // If no report pipe is set, this Dbg() call will be a no-op.
        // If invalid parameter is returned at a different point in this function, there should also be a Dbg()
        // message to differentiate it from this one.
        Dbg(L"DetouredProcessInjector_Inject: Injector is null");
        return ERROR_INVALID_PARAMETER;
    }

    if (!injector->IsValid()) {
        Dbg(L"DetouredProcessInjector_Inject: Injector is not valid");
        return ERROR_INVALID_FUNCTION;
    }

    // Ensure that the report pipe is set so that Dbg() can write to it.
    // This is important for remote injection because the injector can be created externally (e.g., by BuildXL's managed code)
    // and this function is called from external code (e.g., by BuildXL's managed code) where the report pipe is not set.
    if (g_reportFileHandle == NULL || g_reportFileHandle == INVALID_HANDLE_VALUE)
    {
        g_reportFileHandle = injector->ReportPipe();
    }

    return injector->InjectProcess(pid);
}
