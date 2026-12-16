// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include "DebuggingHelpers.h"
#include "ProcessArchitectureDetector.h"
#include "ProcessInjectionPlanner.h"
#include "ProcessPayloadValidator.h"

#include <Detours.BuildXL.h>

#include <string>

/// Injection-policy stage associated with the reported Win32 outcome.
enum class ProcessInjectionDiagnosticStage
{
    Uninitialized = 0,
    ProcessOpen,
    BrokerDeferral,
    Classification,
    PayloadValidation,
    Planning,
    Injection,
};

/// Borrowed classification, payload and route evidence supplied by DetouredProcessInjectorPolicy for one diagnostic emission.
struct ProcessInjectionDiagnosticRecord
{
    ProcessMachineCapabilities Host;
    ProcessArchitecture InjectorRole = ProcessArchitecture::Unsupported;
    DWORD ChildPid = 0;
    ProcessArchitecture PayloadRole = ProcessArchitecture::Unsupported;
    ProcessInjectionDiagnosticStage Stage =
        ProcessInjectionDiagnosticStage::Uninitialized;
    DWORD Error = ERROR_SUCCESS;
    bool DeferredToBroker = false;

    // Borrowed evidence and path remain valid for the formatting call.
    const ProcessArchitectureResult* Injector = nullptr;
    const ProcessArchitectureResult* Child = nullptr;
    PCSTR PayloadPath = nullptr;
    const ProcessPayloadValidationResult* Validation = nullptr;
    const ProcessInjectionPlan* Plan = nullptr;
};

/// Formats available evidence for tracing; a non-ASCII payload path throws std::range_error.
std::wstring FormatProcessInjectionDiagnostic(
    const ProcessInjectionDiagnosticRecord& diagnostic);

/// Registers/queries tracing only for eligible calls and formats only when enabled; returns registration, formatting or write errors while preserving GetLastError.
/// Callback parameters let native tests observe classification, formatting and failure notification without a live ETW provider.
ULONG EmitProcessInjectionDiagnostic(
    bool eligible,
    const ProcessInjectionDiagnosticRecord& diagnostic,
    decltype(BuildXLDetourTraceInitialize)& initialize,
    decltype(BuildXLDetourTraceEnabled)& enabled,
    decltype(GetProcessArchitecture)& classifyInjector,
    decltype(FormatProcessInjectionDiagnostic)& format,
    decltype(BuildXLDetourTraceMessage)& write,
    decltype(DebuggerOutputDebugString)& debuggerOutput);

/// Releases tracing after users quiesce and reports release failures through the supplied trace/debugger callbacks.
void ReleaseProcessInjectionDiagnostics(
    decltype(BuildXLDetourTraceRelease)& release,
    decltype(BuildXLDetourTraceMessage)& write,
    decltype(DebuggerOutputDebugString)& debuggerOutput);
