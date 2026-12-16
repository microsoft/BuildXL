// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"

#include "ProcessInjectionDiagnostics.h"

#include <Detours.BuildXL.TraceMessage.h>
#include <algorithm>
#include <array>
#include <stdexcept>
#include <string_view>
#include <strsafe.h>

// Formats architecture-routing evidence for DetouredProcessInjectorPolicy and preserves explicit registration/write failure notifications.

namespace
{
    void ReportFailure(
        ULONG registrationError,
        ULONG diagnosticError,
        DWORD childPid,
        decltype(BuildXLDetourTraceMessage)& write,
        decltype(DebuggerOutputDebugString)& debuggerOutput)
    {
        if (registrationError == ERROR_SUCCESS && diagnosticError == ERROR_SUCCESS)
        {
            return;
        }

        const DWORD error = GetLastError();
        std::array<wchar_t, 128> message = {};
        const HRESULT formatResult = StringCchPrintfW(
            message.data(),
            message.size(),
            L"BuildXL.ArmInjectionDiagnosticFailure registrationError=%lu error=%lu childPid=%lu",
            registrationError,
            diagnosticError,
            childPid);
        PCWSTR failureMessage = SUCCEEDED(formatResult)
            ? message.data()
            : L"BuildXL.ArmInjectionDiagnosticFailure formatting=failed";

        constexpr UCHAR level = 2;
        const ULONG writeResult = write(level, failureMessage);
        // Failed registration makes a zero-handle write a successful no-op, not a notification.
        if (registrationError != ERROR_SUCCESS || writeResult != ERROR_SUCCESS)
        {
            debuggerOutput(failureMessage, false);
        }

        SetLastError(error);
    }

    std::wstring WidenPayloadPath(PCSTR path)
    {
        const std::string_view asciiPath(path);
        if (!std::all_of(
                asciiPath.cbegin(),
                asciiPath.cend(),
                [](unsigned char value) noexcept
                {
                    return value <= 0x7f;
                }))
        {
            throw std::range_error("Non-ASCII process payload path");
        }

        return std::wstring(asciiPath.cbegin(), asciiPath.cend());
    }

    PCWSTR ArchitectureName(ProcessArchitecture architecture) noexcept
    {
        switch (architecture)
        {
        case ProcessArchitecture::X86:
            return L"x86";
        case ProcessArchitecture::X64:
            return L"x64";
        case ProcessArchitecture::Arm64:
            return L"arm64";
        case ProcessArchitecture::Arm64Ec:
            return L"arm64ec";
        case ProcessArchitecture::Unsupported:
            return L"unsupported";
        }

        return L"unknown";
    }

    PCWSTR PayloadRoleName(ProcessArchitecture architecture) noexcept
    {
        return architecture == ProcessArchitecture::X64
            || architecture == ProcessArchitecture::Arm64Ec
            ? L"x64-compatible"
            : ArchitectureName(architecture);
    }

    PCWSTR DetectionStatusName(ProcessArchitectureDetectionStatus status) noexcept
    {
        switch (status)
        {
        case ProcessArchitectureDetectionStatus::Uninitialized:
            return L"uninitialized";
        case ProcessArchitectureDetectionStatus::Succeeded:
            return L"succeeded";
        case ProcessArchitectureDetectionStatus::ProcessMachineQueryFailed:
            return L"process-machine-query-failed";
        case ProcessArchitectureDetectionStatus::MainImageQueryFailed:
            return L"main-image-query-failed";
        case ProcessArchitectureDetectionStatus::UnsupportedEvidence:
            return L"unsupported-evidence";
        }

        return L"unknown";
    }

    PCWSTR ValidationStatusName(ProcessPayloadValidationStatus status) noexcept
    {
        switch (status)
        {
        case ProcessPayloadValidationStatus::Uninitialized:
            return L"uninitialized";
        case ProcessPayloadValidationStatus::Succeeded:
            return L"succeeded";
        case ProcessPayloadValidationStatus::PathMissing:
            return L"path-missing";
        case ProcessPayloadValidationStatus::OpenFailed:
            return L"open-failed";
        case ProcessPayloadValidationStatus::MappingFailed:
            return L"mapping-failed";
        case ProcessPayloadValidationStatus::ImageReadFailed:
            return L"image-read-failed";
        case ProcessPayloadValidationStatus::IdentityMismatch:
            return L"identity-mismatch";
        case ProcessPayloadValidationStatus::PathConversionFailed:
            return L"path-conversion-failed";
        }

        return L"unknown";
    }

    PCWSTR RouteName(ProcessInjectionRoute route) noexcept
    {
        switch (route)
        {
        case ProcessInjectionRoute::Rejected:
            return L"rejected";
        case ProcessInjectionRoute::Local:
            return L"local";
        case ProcessInjectionRoute::Remote:
            return L"broker";
        }

        return L"unknown";
    }

    PCWSTR StageName(ProcessInjectionDiagnosticStage stage) noexcept
    {
        switch (stage)
        {
        case ProcessInjectionDiagnosticStage::Uninitialized:
            return L"uninitialized";
        case ProcessInjectionDiagnosticStage::ProcessOpen:
            return L"process-open";
        case ProcessInjectionDiagnosticStage::BrokerDeferral:
            return L"broker-deferral";
        case ProcessInjectionDiagnosticStage::Classification:
            return L"classification";
        case ProcessInjectionDiagnosticStage::PayloadValidation:
            return L"payload-validation";
        case ProcessInjectionDiagnosticStage::Planning:
            return L"planning";
        case ProcessInjectionDiagnosticStage::Injection:
            return L"injection";
        }

        return L"unknown";
    }

    void AppendField(
        std::wstring& message,
        const std::wstring& name,
        const std::wstring& value)
    {
        message.append(L" ").append(name).append(L"=").append(value);
    }

    void AppendProcess(
        std::wstring& message,
        PCWSTR name,
        const ProcessArchitectureResult* result,
        bool deferred)
    {
        const std::wstring prefix(name);
        const PCWSTR unavailable = deferred ? L"deferred" : L"unavailable";
        const bool hasImageEvidence = result != nullptr
            && (result->Status == ProcessArchitectureDetectionStatus::Succeeded
                || result->Status == ProcessArchitectureDetectionStatus::UnsupportedEvidence);

        AppendField(message, prefix + L"Class",
            hasImageEvidence ? ArchitectureName(result->Architecture) : unavailable);
        AppendField(message, prefix + L"Status",
            result != nullptr ? DetectionStatusName(result->Status) : unavailable);
        AppendField(message, prefix + L"Error",
            result != nullptr ? std::to_wstring(result->Error) : unavailable);
        AppendField(message, prefix + L"ProcessMachine",
            hasImageEvidence ? std::to_wstring(result->Evidence.ProcessMachine) : unavailable);
        AppendField(message, prefix + L"ImageMachine",
            hasImageEvidence ? std::to_wstring(result->Evidence.ImageMachine) : unavailable);
        AppendField(message, prefix + L"MachineAttributes",
            hasImageEvidence ? std::to_wstring(result->Evidence.MachineAttributes) : unavailable);
        AppendField(message, prefix + L"Chpe",
            hasImageEvidence ? std::to_wstring(result->Evidence.HasChpeMetadata) : unavailable);

        const bool hasWow64Evidence =
            result != nullptr && result->HasWow64Process2Information;
        AppendField(message, prefix + L"Wow64Status",
            hasWow64Evidence ? L"available" : unavailable);
        AppendField(message, prefix + L"Wow64ProcessMachine",
            hasWow64Evidence ? std::to_wstring(result->Wow64ProcessMachine) : unavailable);
        AppendField(message, prefix + L"Wow64NativeMachine",
            hasWow64Evidence ? std::to_wstring(result->Wow64NativeMachine) : unavailable);
        AppendField(message, prefix + L"Wow64Error",
            result != nullptr ? std::to_wstring(result->Wow64Process2Error) : unavailable);
    }
}

std::wstring FormatProcessInjectionDiagnostic(
    const ProcessInjectionDiagnosticRecord& diagnostic)
{
    std::wstring message = L"BuildXL.ArmInjection";
    AppendField(message, L"hostMachine", std::to_wstring(diagnostic.Host.NativeMachine));
    AppendField(message, L"machineInfo", std::to_wstring(diagnostic.Host.SupportsProcessMachineTypeInfo));
    AppendField(message, L"injectorRole", PayloadRoleName(diagnostic.InjectorRole));
    AppendProcess(message, L"injector", diagnostic.Injector, false);
    AppendField(message, L"childPid", std::to_wstring(diagnostic.ChildPid));
    AppendProcess(message, L"child", diagnostic.Child, diagnostic.DeferredToBroker);
    AppendField(message, L"arm64x", L"undetermined");

    const PCWSTR unavailable = diagnostic.DeferredToBroker ? L"deferred" : L"unavailable";
    AppendField(message, L"payloadRole",
        diagnostic.PayloadPath != nullptr ? PayloadRoleName(diagnostic.PayloadRole) : unavailable);
    AppendField(message, L"payloadPath",
        L"\"" + (diagnostic.PayloadPath != nullptr
            ? WidenPayloadPath(diagnostic.PayloadPath)
            : std::wstring(unavailable)) + L"\"");

    const ProcessPayloadValidationResult* validation = diagnostic.Validation;
    AppendField(message, L"validation",
        validation != nullptr ? ValidationStatusName(validation->Status) : unavailable);
    AppendField(message, L"validationError",
        validation != nullptr ? std::to_wstring(validation->Error) : unavailable);
    const bool hasPayloadImage = validation != nullptr
        && (validation->Status == ProcessPayloadValidationStatus::Succeeded
            || validation->Status == ProcessPayloadValidationStatus::IdentityMismatch);
    AppendField(message, L"payloadMachine",
        hasPayloadImage ? std::to_wstring(validation->Image.Machine) : unavailable);
    AppendField(message, L"payloadChpe",
        hasPayloadImage ? std::to_wstring(validation->Image.HasChpeMetadata) : unavailable);
    AppendField(message, L"route",
        diagnostic.Plan != nullptr
            ? RouteName(diagnostic.Plan->Route)
            : diagnostic.DeferredToBroker ? L"broker-deferred" : L"not-planned");
    AppendField(message, L"stage", StageName(diagnostic.Stage));
    AppendField(message, L"error", std::to_wstring(diagnostic.Error));
    return message;
}

ULONG EmitProcessInjectionDiagnostic(
    bool eligible,
    const ProcessInjectionDiagnosticRecord& diagnostic,
    decltype(BuildXLDetourTraceInitialize)& initialize,
    decltype(BuildXLDetourTraceEnabled)& enabled,
    decltype(GetProcessArchitecture)& classifyInjector,
    decltype(FormatProcessInjectionDiagnostic)& format,
    decltype(BuildXLDetourTraceMessage)& write,
    decltype(DebuggerOutputDebugString)& debuggerOutput)
{
    if (!eligible)
    {
        return ERROR_SUCCESS;
    }

    constexpr UCHAR level = 4;
    const DWORD error = GetLastError();
    const ULONG registrationError = initialize();
    ULONG result = ERROR_SUCCESS;
    if (registrationError == ERROR_SUCCESS && enabled(level))
    {
        const ProcessArchitectureResult injector = classifyInjector(GetCurrentProcess());
        ProcessInjectionDiagnosticRecord prepared = diagnostic;
        prepared.Injector = &injector;
        result = BuildXLDetoursTracing::WriteFormattedMessage(
            level, enabled, [&]() { return format(prepared); }, write);
    }

    ReportFailure(registrationError, result, diagnostic.ChildPid, write, debuggerOutput);
    SetLastError(error);
    return registrationError != ERROR_SUCCESS ? registrationError : result;
}

void ReleaseProcessInjectionDiagnostics(
    decltype(BuildXLDetourTraceRelease)& release,
    decltype(BuildXLDetourTraceMessage)& write,
    decltype(DebuggerOutputDebugString)& debuggerOutput)
{
    ReportFailure(ERROR_SUCCESS, release(), 0, write, debuggerOutput);
}
