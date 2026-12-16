// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "ProcessInjectionDiagnostics.h"

#include <limits>
#include <new>
#include <stdexcept>
#include <string>

BOOST_AUTO_TEST_SUITE(ProcessInjectionDiagnosticsTests)

BOOST_AUTO_TEST_CASE(FormatsClassifiedArmInjectionOutcome)
{
    ProcessArchitectureResult injector = {};
    injector.Status = ProcessArchitectureDetectionStatus::Succeeded;
    injector.Architecture = ProcessArchitecture::Arm64Ec;
    injector.Evidence.ProcessMachine = IMAGE_FILE_MACHINE_AMD64;
    injector.Evidence.ImageMachine = IMAGE_FILE_MACHINE_AMD64;
    injector.Evidence.MachineAttributes = 2;
    injector.Evidence.HasChpeMetadata = true;
    injector.HasWow64Process2Information = true;
    injector.Wow64ProcessMachine = IMAGE_FILE_MACHINE_UNKNOWN;
    injector.Wow64NativeMachine = IMAGE_FILE_MACHINE_ARM64;

    ProcessArchitectureResult child = {};
    child.Status = ProcessArchitectureDetectionStatus::Succeeded;
    child.Architecture = ProcessArchitecture::X86;
    child.Evidence.ProcessMachine = IMAGE_FILE_MACHINE_I386;
    child.Evidence.ImageMachine = IMAGE_FILE_MACHINE_I386;
    child.Evidence.MachineAttributes = 3;
    child.HasWow64Process2Information = true;
    child.Wow64ProcessMachine = IMAGE_FILE_MACHINE_I386;
    child.Wow64NativeMachine = IMAGE_FILE_MACHINE_ARM64;

    ProcessPayloadValidationResult validation = {};
    validation.Status = ProcessPayloadValidationStatus::Succeeded;
    validation.Image.Machine = IMAGE_FILE_MACHINE_I386;
    validation.Image.OptionalHeaderMagic = IMAGE_NT_OPTIONAL_HDR32_MAGIC;
    validation.Image.IsDll = true;

    ProcessInjectionPlan plan = {};
    plan.Route = ProcessInjectionRoute::Local;
    plan.RequiredPayload = ProcessArchitecture::X86;

    const std::wstring segment(128, L'p');
    const std::wstring payloadPath =
        L"C:\\" + segment + L"\\" + segment + L"\\" + segment
        + L"\\" + segment + L"\\DetoursServices.dll";
    const std::string asciiSegment(128, 'p');
    const std::string asciiPayloadPath =
        "C:\\" + asciiSegment + "\\" + asciiSegment + "\\" + asciiSegment
        + "\\" + asciiSegment + "\\DetoursServices.dll";

    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.Host.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    diagnostic.Host.SupportsProcessMachineTypeInfo = true;
    diagnostic.InjectorRole = ProcessArchitecture::X64;
    diagnostic.Injector = &injector;
    diagnostic.ChildPid = 8123;
    diagnostic.Child = &child;
    diagnostic.PayloadRole = ProcessArchitecture::X86;
    diagnostic.PayloadPath = asciiPayloadPath.c_str();
    diagnostic.Validation = &validation;
    diagnostic.Plan = &plan;
    diagnostic.Stage = ProcessInjectionDiagnosticStage::Injection;
    diagnostic.Error = ERROR_ACCESS_DENIED;

    const std::wstring expected =
        L"BuildXL.ArmInjection hostMachine=43620 machineInfo=1"
        L" injectorRole=x64-compatible"
        L" injectorClass=arm64ec injectorStatus=succeeded injectorError=0"
        L" injectorProcessMachine=34404 injectorImageMachine=34404"
        L" injectorMachineAttributes=2 injectorChpe=1"
        L" injectorWow64Status=available injectorWow64ProcessMachine=0"
        L" injectorWow64NativeMachine=43620 injectorWow64Error=0"
        L" childPid=8123 childClass=x86 childStatus=succeeded childError=0"
        L" childProcessMachine=332 childImageMachine=332"
        L" childMachineAttributes=3 childChpe=0"
        L" childWow64Status=available childWow64ProcessMachine=332"
        L" childWow64NativeMachine=43620 childWow64Error=0"
        L" arm64x=undetermined payloadRole=x86 payloadPath=\""
        + payloadPath
        + L"\" validation=succeeded validationError=0"
        L" payloadMachine=332 payloadChpe=0 route=local"
        L" stage=injection error=5";

    BOOST_CHECK(FormatProcessInjectionDiagnostic(diagnostic) == expected);
}

BOOST_AUTO_TEST_CASE(FormatsBrokerDeferralWithoutChildEvidence)
{
    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.Host.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    diagnostic.Host.SupportsProcessMachineTypeInfo = true;
    diagnostic.InjectorRole = ProcessArchitecture::X86;
    diagnostic.ChildPid = 8123;
    diagnostic.DeferredToBroker = true;
    diagnostic.Stage = ProcessInjectionDiagnosticStage::BrokerDeferral;
    diagnostic.Error = ERROR_RETRY;

    const std::wstring expected =
        L"BuildXL.ArmInjection hostMachine=43620 machineInfo=1 injectorRole=x86"
        L" injectorClass=unavailable injectorStatus=unavailable injectorError=unavailable"
        L" injectorProcessMachine=unavailable injectorImageMachine=unavailable"
        L" injectorMachineAttributes=unavailable injectorChpe=unavailable"
        L" injectorWow64Status=unavailable injectorWow64ProcessMachine=unavailable"
        L" injectorWow64NativeMachine=unavailable injectorWow64Error=unavailable"
        L" childPid=8123 childClass=deferred childStatus=deferred childError=deferred"
        L" childProcessMachine=deferred childImageMachine=deferred"
        L" childMachineAttributes=deferred childChpe=deferred"
        L" childWow64Status=deferred childWow64ProcessMachine=deferred"
        L" childWow64NativeMachine=deferred childWow64Error=deferred"
        L" arm64x=undetermined payloadRole=deferred payloadPath=\"deferred\""
        L" validation=deferred validationError=deferred"
        L" payloadMachine=deferred payloadChpe=deferred route=broker-deferred"
        L" stage=broker-deferral error=1237";

    BOOST_CHECK(FormatProcessInjectionDiagnostic(diagnostic) == expected);
}

BOOST_AUTO_TEST_CASE(FormatsClassificationFailureWithoutImageEvidence)
{
    for (bool hasWow64Information : { false, true })
    {
        BOOST_TEST_CONTEXT("WOW64 information available " << hasWow64Information)
        {
            ProcessArchitectureResult child = {};
            child.Status = ProcessArchitectureDetectionStatus::ProcessMachineQueryFailed;
            child.Error = ERROR_ACCESS_DENIED;
            child.HasWow64Process2Information = hasWow64Information;
            child.Wow64ProcessMachine = IMAGE_FILE_MACHINE_I386;
            child.Wow64NativeMachine = IMAGE_FILE_MACHINE_ARM64;
            child.Wow64Process2Error = hasWow64Information
                ? ERROR_SUCCESS
                : ERROR_CALL_NOT_IMPLEMENTED;

            ProcessInjectionDiagnosticRecord diagnostic = {};
            diagnostic.Host.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
            diagnostic.Host.SupportsProcessMachineTypeInfo = true;
            diagnostic.InjectorRole = ProcessArchitecture::X64;
            diagnostic.ChildPid = 8123;
            diagnostic.Child = &child;
            diagnostic.Stage = ProcessInjectionDiagnosticStage::Classification;
            diagnostic.Error = ERROR_ACCESS_DENIED;

            const std::wstring wow64Fields = hasWow64Information
                ? L" childWow64Status=available childWow64ProcessMachine=332"
                  L" childWow64NativeMachine=43620 childWow64Error=0"
                : L" childWow64Status=unavailable childWow64ProcessMachine=unavailable"
                  L" childWow64NativeMachine=unavailable childWow64Error=120";
            const std::wstring expected =
                L"BuildXL.ArmInjection hostMachine=43620 machineInfo=1"
                L" injectorRole=x64-compatible"
                L" injectorClass=unavailable injectorStatus=unavailable injectorError=unavailable"
                L" injectorProcessMachine=unavailable injectorImageMachine=unavailable"
                L" injectorMachineAttributes=unavailable injectorChpe=unavailable"
                L" injectorWow64Status=unavailable injectorWow64ProcessMachine=unavailable"
                L" injectorWow64NativeMachine=unavailable injectorWow64Error=unavailable"
                L" childPid=8123 childClass=unavailable"
                L" childStatus=process-machine-query-failed childError=5"
                L" childProcessMachine=unavailable childImageMachine=unavailable"
                L" childMachineAttributes=unavailable childChpe=unavailable"
                + wow64Fields
                + L" arm64x=undetermined payloadRole=unavailable payloadPath=\"unavailable\""
                L" validation=unavailable validationError=unavailable"
                L" payloadMachine=unavailable payloadChpe=unavailable route=not-planned"
                L" stage=classification error=5";

            BOOST_CHECK(FormatProcessInjectionDiagnostic(diagnostic) == expected);
        }
    }
}

BOOST_AUTO_TEST_CASE(FormatsPayloadIdentityMismatchWithActualImage)
{
    ProcessArchitectureResult child = {};
    child.Status = ProcessArchitectureDetectionStatus::Succeeded;
    child.Architecture = ProcessArchitecture::Arm64;
    child.Evidence.ProcessMachine = IMAGE_FILE_MACHINE_ARM64;
    child.Evidence.ImageMachine = IMAGE_FILE_MACHINE_ARM64;
    child.Wow64Process2Error = ERROR_CALL_NOT_IMPLEMENTED;

    ProcessPayloadValidationResult validation = {};
    validation.Status = ProcessPayloadValidationStatus::IdentityMismatch;
    validation.Image.Machine = IMAGE_FILE_MACHINE_AMD64;
    validation.Image.OptionalHeaderMagic = IMAGE_NT_OPTIONAL_HDR64_MAGIC;
    validation.Image.HasChpeMetadata = true;
    validation.Image.IsDll = true;
    validation.Error = ERROR_BAD_EXE_FORMAT;

    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.Host.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    diagnostic.Host.SupportsProcessMachineTypeInfo = true;
    diagnostic.InjectorRole = ProcessArchitecture::X64;
    diagnostic.ChildPid = 8123;
    diagnostic.Child = &child;
    diagnostic.PayloadRole = ProcessArchitecture::Arm64;
    diagnostic.PayloadPath = "C:\\payloads\\wrong\\DetoursServices.dll";
    diagnostic.Validation = &validation;
    diagnostic.Stage = ProcessInjectionDiagnosticStage::PayloadValidation;
    diagnostic.Error = ERROR_BAD_EXE_FORMAT;

    const std::wstring expected =
        L"BuildXL.ArmInjection hostMachine=43620 machineInfo=1"
        L" injectorRole=x64-compatible"
        L" injectorClass=unavailable injectorStatus=unavailable injectorError=unavailable"
        L" injectorProcessMachine=unavailable injectorImageMachine=unavailable"
        L" injectorMachineAttributes=unavailable injectorChpe=unavailable"
        L" injectorWow64Status=unavailable injectorWow64ProcessMachine=unavailable"
        L" injectorWow64NativeMachine=unavailable injectorWow64Error=unavailable"
        L" childPid=8123 childClass=arm64 childStatus=succeeded childError=0"
        L" childProcessMachine=43620 childImageMachine=43620"
        L" childMachineAttributes=0 childChpe=0"
        L" childWow64Status=unavailable childWow64ProcessMachine=unavailable"
        L" childWow64NativeMachine=unavailable childWow64Error=120"
        L" arm64x=undetermined payloadRole=arm64"
        L" payloadPath=\"C:\\payloads\\wrong\\DetoursServices.dll\""
        L" validation=identity-mismatch validationError=193"
        L" payloadMachine=34404 payloadChpe=1 route=not-planned"
        L" stage=payload-validation error=193";

    BOOST_CHECK(FormatProcessInjectionDiagnostic(diagnostic) == expected);
}

// EmitProcessInjectionDiagnostic
BOOST_AUTO_TEST_SUITE(Emission)

namespace
{
    struct EmitterCall
    {
        BOOL ProviderIsEnabled = TRUE;
        bool DisableAfterFirstQuery = false;
        bool FailFormatAllocation = false;
        bool FailFormatLength = false;
        ULONG RegistrationError = ERROR_SUCCESS;
        ULONG WriteResult = ERROR_SUCCESS;
        ULONG FailureWriteResult = ERROR_SUCCESS;
        ProcessArchitectureDetectionStatus ClassificationStatus =
            ProcessArchitectureDetectionStatus::Succeeded;
        ProcessArchitecture Classification = ProcessArchitecture::Arm64Ec;
        DWORD ClassificationError = ERROR_SUCCESS;
        unsigned InitializeCalls = 0;
        unsigned EnabledCalls = 0;
        unsigned ClassifyCalls = 0;
        unsigned FormatCalls = 0;
        unsigned WriteCalls = 0;
        unsigned DebugCalls = 0;
        // Decimal call order keeps noexcept classification sensing allocation-free.
        unsigned Sequence = 0;
        UCHAR EnabledLevel = 0;
        UCHAR WriteLevel = 0;
        UCHAR FirstWriteLevel = 0;
        bool ShouldBreak = true;
        HANDLE ClassifiedProcess = nullptr;
        ProcessArchitecture InjectorRole = ProcessArchitecture::Unsupported;
        ProcessArchitecture Injector = ProcessArchitecture::Unsupported;
        ProcessArchitectureDetectionStatus InjectorStatus =
            ProcessArchitectureDetectionStatus::Uninitialized;
        DWORD InjectorError = ERROR_SUCCESS;
        DWORD ChildPid = 0;
        DWORD RecordError = ERROR_SUCCESS;
        const ProcessArchitectureResult* Child = nullptr;
        const ProcessPayloadValidationResult* Validation = nullptr;
        const ProcessInjectionPlan* Plan = nullptr;
        std::string PayloadPath;
        std::wstring Message;
        std::wstring FirstMessage;
        std::wstring DebugMessage;
    };

    EmitterCall s_emitterCall;

    ULONG WINAPI Initialize()
    {
        ++s_emitterCall.InitializeCalls;
        s_emitterCall.Sequence = s_emitterCall.Sequence * 10 + 1;
        SetLastError(ERROR_INVALID_HANDLE);
        return s_emitterCall.RegistrationError;
    }

    BOOL WINAPI Enabled(UCHAR level)
    {
        ++s_emitterCall.EnabledCalls;
        s_emitterCall.EnabledLevel = level;
        s_emitterCall.Sequence = s_emitterCall.Sequence * 10 + 2;
        SetLastError(ERROR_INVALID_FUNCTION);
        return s_emitterCall.ProviderIsEnabled
            && (!s_emitterCall.DisableAfterFirstQuery || s_emitterCall.EnabledCalls == 1);
    }

    ProcessArchitectureResult Classify(HANDLE processHandle) noexcept
    {
        ++s_emitterCall.ClassifyCalls;
        s_emitterCall.ClassifiedProcess = processHandle;
        s_emitterCall.Sequence = s_emitterCall.Sequence * 10 + 3;
        ProcessArchitectureResult result = {};
        result.Status = s_emitterCall.ClassificationStatus;
        result.Architecture = s_emitterCall.Classification;
        result.Error = s_emitterCall.ClassificationError;
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return result;
    }

    std::wstring Format(const ProcessInjectionDiagnosticRecord& diagnostic)
    {
        ++s_emitterCall.FormatCalls;
        s_emitterCall.Sequence = s_emitterCall.Sequence * 10 + 4;
        s_emitterCall.InjectorRole = diagnostic.InjectorRole;
        s_emitterCall.Injector = diagnostic.Injector != nullptr
            ? diagnostic.Injector->Architecture
            : ProcessArchitecture::Unsupported;
        s_emitterCall.InjectorStatus = diagnostic.Injector != nullptr
            ? diagnostic.Injector->Status
            : ProcessArchitectureDetectionStatus::Uninitialized;
        s_emitterCall.InjectorError = diagnostic.Injector != nullptr
            ? diagnostic.Injector->Error
            : ERROR_SUCCESS;
        s_emitterCall.ChildPid = diagnostic.ChildPid;
        s_emitterCall.RecordError = diagnostic.Error;
        s_emitterCall.Child = diagnostic.Child;
        s_emitterCall.Validation = diagnostic.Validation;
        s_emitterCall.Plan = diagnostic.Plan;
        s_emitterCall.PayloadPath = diagnostic.PayloadPath != nullptr ? diagnostic.PayloadPath : "";
        SetLastError(ERROR_INVALID_PARAMETER);
        if (s_emitterCall.FailFormatAllocation)
        {
            throw std::bad_alloc();
        }

        if (s_emitterCall.FailFormatLength)
        {
            const std::length_error error("captured length failure");
            SetLastError(ERROR_INVALID_PARAMETER);
            throw error;
        }

        return L"prepared ARM outcome";
    }

    ULONG WINAPI Write(UCHAR level, PCWSTR message)
    {
        ++s_emitterCall.WriteCalls;
        if (s_emitterCall.WriteCalls == 1)
        {
            s_emitterCall.FirstWriteLevel = level;
            s_emitterCall.FirstMessage = message;
        }

        s_emitterCall.WriteLevel = level;
        s_emitterCall.Message = message;
        s_emitterCall.Sequence = s_emitterCall.Sequence * 10 + 5;
        SetLastError(ERROR_INVALID_DATA);
        return s_emitterCall.WriteCalls == 1
            ? s_emitterCall.WriteResult
            : s_emitterCall.FailureWriteResult;
    }

    void Debug(PCWSTR message, bool shouldBreak)
    {
        ++s_emitterCall.DebugCalls;
        s_emitterCall.ShouldBreak = shouldBreak;
        s_emitterCall.DebugMessage = message;
        s_emitterCall.Sequence = s_emitterCall.Sequence * 10 + 6;
        SetLastError(ERROR_ACCESS_DENIED);
    }
}

BOOST_AUTO_TEST_CASE(PreparesOnlyEligibleEnabledOutcomes)
{
    ProcessArchitectureResult suppliedInjector = {};
    suppliedInjector.Architecture = ProcessArchitecture::Arm64;
    ProcessArchitectureResult child = {};
    child.Architecture = ProcessArchitecture::X86;
    ProcessPayloadValidationResult validation = {};
    ProcessInjectionPlan plan = {};
    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.Host = { IMAGE_FILE_MACHINE_ARM64, true };
    diagnostic.InjectorRole = ProcessArchitecture::X64;
    diagnostic.Injector = &suppliedInjector;
    diagnostic.ChildPid = 1234;
    diagnostic.Error = ERROR_BAD_EXE_FORMAT;
    diagnostic.Child = &child;
    diagnostic.Validation = &validation;
    diagnostic.Plan = &plan;
    diagnostic.PayloadPath = "x86\\DetoursServices.dll";

    for (bool eligible : { false, true })
    {
        for (bool enabled : { false, true })
        {
            BOOST_TEST_CONTEXT("eligible " << eligible << ", enabled " << enabled)
            {
                s_emitterCall = {};
                s_emitterCall.ProviderIsEnabled = enabled ? TRUE : FALSE;

                SetLastError(ERROR_RETRY);
                const ULONG result = EmitProcessInjectionDiagnostic(
                    eligible, diagnostic, Initialize, Enabled, Classify, Format, Write, Debug);
                const DWORD lastError = GetLastError();
                const bool prepared = eligible && enabled;

                BOOST_CHECK_EQUAL(result, ERROR_SUCCESS);
                BOOST_CHECK_EQUAL(lastError, ERROR_RETRY);
                BOOST_CHECK_EQUAL(s_emitterCall.InitializeCalls, eligible ? 1U : 0U);
                BOOST_CHECK_EQUAL(s_emitterCall.EnabledCalls, eligible ? (enabled ? 2U : 1U) : 0U);
                BOOST_CHECK_EQUAL(s_emitterCall.ClassifyCalls, prepared ? 1U : 0U);
                BOOST_CHECK_EQUAL(s_emitterCall.FormatCalls, prepared ? 1U : 0U);
                BOOST_CHECK_EQUAL(s_emitterCall.WriteCalls, prepared ? 1U : 0U);
                BOOST_CHECK_EQUAL(s_emitterCall.DebugCalls, 0U);
                BOOST_CHECK_EQUAL(s_emitterCall.Sequence, eligible ? (enabled ? 123245U : 12U) : 0U);
                BOOST_CHECK_EQUAL(s_emitterCall.EnabledLevel, eligible ? 4 : 0);
                BOOST_CHECK_EQUAL(s_emitterCall.WriteLevel, prepared ? 4 : 0);
                BOOST_CHECK(s_emitterCall.ClassifiedProcess == (prepared ? GetCurrentProcess() : nullptr));
                BOOST_CHECK(s_emitterCall.InjectorRole == (prepared ? ProcessArchitecture::X64 : ProcessArchitecture::Unsupported));
                BOOST_CHECK(s_emitterCall.Injector == (prepared ? ProcessArchitecture::Arm64Ec : ProcessArchitecture::Unsupported));
                BOOST_CHECK_EQUAL(s_emitterCall.ChildPid, prepared ? 1234U : 0U);
                BOOST_CHECK_EQUAL(s_emitterCall.RecordError, prepared ? ERROR_BAD_EXE_FORMAT : ERROR_SUCCESS);
                BOOST_CHECK(s_emitterCall.Child == (prepared ? &child : nullptr));
                BOOST_CHECK(s_emitterCall.Validation == (prepared ? &validation : nullptr));
                BOOST_CHECK(s_emitterCall.Plan == (prepared ? &plan : nullptr));
                BOOST_CHECK(s_emitterCall.PayloadPath == (prepared ? diagnostic.PayloadPath : ""));
                BOOST_CHECK(s_emitterCall.Message == (prepared ? L"prepared ARM outcome" : L""));
            }
        }
    }
}

BOOST_AUTO_TEST_CASE(ForwardsRegistrationFailureBeforePreparation)
{
    constexpr ULONG maximum = (std::numeric_limits<ULONG>::max)();
    s_emitterCall = {};
    s_emitterCall.RegistrationError = maximum;
    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.ChildPid = maximum;
    diagnostic.Error = ERROR_BAD_EXE_FORMAT;

    SetLastError(ERROR_TIMEOUT);
    const ULONG result = EmitProcessInjectionDiagnostic(
        true, diagnostic, Initialize, Enabled, Classify, Format, Write, Debug);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, maximum);
    BOOST_CHECK_EQUAL(diagnostic.Error, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(lastError, ERROR_TIMEOUT);
    BOOST_CHECK_EQUAL(s_emitterCall.InitializeCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.EnabledCalls, 0U);
    BOOST_CHECK_EQUAL(s_emitterCall.ClassifyCalls, 0U);
    BOOST_CHECK_EQUAL(s_emitterCall.FormatCalls, 0U);
    BOOST_CHECK_EQUAL(s_emitterCall.WriteCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.DebugCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.Sequence, 156U);
    BOOST_CHECK_EQUAL(s_emitterCall.WriteLevel, 2);
    BOOST_CHECK(s_emitterCall.Message ==
        L"BuildXL.ArmInjectionDiagnosticFailure registrationError=4294967295 error=0 childPid=4294967295");
    BOOST_CHECK(s_emitterCall.DebugMessage == s_emitterCall.Message);
    BOOST_CHECK(!s_emitterCall.ShouldBreak);
}

BOOST_AUTO_TEST_CASE(ForwardsWriteFailureWithoutReplacingOutcome)
{
    s_emitterCall = {};
    s_emitterCall.WriteResult = ERROR_ACCESS_DENIED;
    s_emitterCall.FailureWriteResult = ERROR_WRITE_FAULT;
    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.ChildPid = 9012;
    diagnostic.Error = ERROR_BAD_EXE_FORMAT;

    SetLastError(ERROR_TIMEOUT);
    const ULONG result = EmitProcessInjectionDiagnostic(
        true, diagnostic, Initialize, Enabled, Classify, Format, Write, Debug);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_ACCESS_DENIED);
    BOOST_CHECK_EQUAL(diagnostic.Error, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(lastError, ERROR_TIMEOUT);
    BOOST_CHECK_EQUAL(s_emitterCall.InitializeCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.EnabledCalls, 2U);
    BOOST_CHECK_EQUAL(s_emitterCall.ClassifyCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.FormatCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.RecordError, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(s_emitterCall.WriteCalls, 2U);
    BOOST_CHECK_EQUAL(s_emitterCall.DebugCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.Sequence, 12324556U);
    BOOST_CHECK_EQUAL(s_emitterCall.FirstWriteLevel, 4);
    BOOST_CHECK_EQUAL(s_emitterCall.WriteLevel, 2);
    BOOST_CHECK(s_emitterCall.FirstMessage == L"prepared ARM outcome");
    BOOST_CHECK(s_emitterCall.Message ==
        L"BuildXL.ArmInjectionDiagnosticFailure registrationError=0 error=5 childPid=9012");
    BOOST_CHECK(s_emitterCall.DebugMessage == s_emitterCall.Message);
    BOOST_CHECK(!s_emitterCall.ShouldBreak);
}

BOOST_AUTO_TEST_CASE(RechecksEnablementBeforeFormattingPreparedOutcome)
{
    s_emitterCall = {};
    s_emitterCall.DisableAfterFirstQuery = true;
    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.Error = ERROR_BAD_EXE_FORMAT;

    SetLastError(ERROR_TIMEOUT);
    const ULONG result = EmitProcessInjectionDiagnostic(
        true, diagnostic, Initialize, Enabled, Classify, Format, Write, Debug);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_SUCCESS);
    BOOST_CHECK_EQUAL(diagnostic.Error, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(lastError, ERROR_TIMEOUT);
    BOOST_CHECK_EQUAL(s_emitterCall.InitializeCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.EnabledCalls, 2U);
    BOOST_CHECK_EQUAL(s_emitterCall.ClassifyCalls, 1U);
    BOOST_CHECK(s_emitterCall.ClassifiedProcess == GetCurrentProcess());
    BOOST_CHECK_EQUAL(s_emitterCall.FormatCalls, 0U);
    BOOST_CHECK_EQUAL(s_emitterCall.WriteCalls, 0U);
    BOOST_CHECK_EQUAL(s_emitterCall.DebugCalls, 0U);
    BOOST_CHECK_EQUAL(s_emitterCall.Sequence, 1232U);
    BOOST_CHECK_EQUAL(s_emitterCall.EnabledLevel, 4);
    BOOST_CHECK(s_emitterCall.Message.empty());
}

BOOST_AUTO_TEST_CASE(PreservesOutcomeWhenInjectorIdentityIsUnavailable)
{
    s_emitterCall = {};
    s_emitterCall.ClassificationStatus = ProcessArchitectureDetectionStatus::ProcessMachineQueryFailed;
    s_emitterCall.Classification = ProcessArchitecture::Unsupported;
    s_emitterCall.ClassificationError = ERROR_NOT_SUPPORTED;
    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.ChildPid = 6543;
    diagnostic.Error = ERROR_BAD_EXE_FORMAT;

    SetLastError(ERROR_TIMEOUT);
    const ULONG result = EmitProcessInjectionDiagnostic(
        true, diagnostic, Initialize, Enabled, Classify, Format, Write, Debug);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_SUCCESS);
    BOOST_CHECK_EQUAL(diagnostic.Error, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(lastError, ERROR_TIMEOUT);
    BOOST_CHECK_EQUAL(s_emitterCall.InitializeCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.EnabledCalls, 2U);
    BOOST_CHECK_EQUAL(s_emitterCall.ClassifyCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.FormatCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.WriteCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.DebugCalls, 0U);
    BOOST_CHECK_EQUAL(s_emitterCall.Sequence, 123245U);
    BOOST_CHECK(s_emitterCall.Injector == ProcessArchitecture::Unsupported);
    BOOST_CHECK(s_emitterCall.InjectorStatus == ProcessArchitectureDetectionStatus::ProcessMachineQueryFailed);
    BOOST_CHECK_EQUAL(s_emitterCall.InjectorError, ERROR_NOT_SUPPORTED);
    BOOST_CHECK_EQUAL(s_emitterCall.RecordError, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(s_emitterCall.ChildPid, 6543U);
    BOOST_CHECK_EQUAL(s_emitterCall.WriteLevel, 4);
    BOOST_CHECK(s_emitterCall.Message == L"prepared ARM outcome");
}

BOOST_AUTO_TEST_CASE(ForwardsFormatterAllocationFailureToBoundedNotification)
{
    s_emitterCall = {};
    s_emitterCall.FailFormatAllocation = true;
    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.ChildPid = 7654;
    diagnostic.Error = ERROR_BAD_EXE_FORMAT;

    SetLastError(ERROR_TIMEOUT);
    const ULONG result = EmitProcessInjectionDiagnostic(
        true, diagnostic, Initialize, Enabled, Classify, Format, Write, Debug);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_NOT_ENOUGH_MEMORY);
    BOOST_CHECK_EQUAL(diagnostic.Error, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(lastError, ERROR_TIMEOUT);
    BOOST_CHECK_EQUAL(s_emitterCall.InitializeCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.EnabledCalls, 2U);
    BOOST_CHECK_EQUAL(s_emitterCall.ClassifyCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.FormatCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.RecordError, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(s_emitterCall.WriteCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.DebugCalls, 0U);
    BOOST_CHECK_EQUAL(s_emitterCall.Sequence, 123245U);
    BOOST_CHECK_EQUAL(s_emitterCall.FirstWriteLevel, 2);
    BOOST_CHECK(s_emitterCall.FirstMessage ==
        L"BuildXL.ArmInjectionDiagnosticFailure registrationError=0 error=8 childPid=7654");
    BOOST_CHECK(s_emitterCall.Message == s_emitterCall.FirstMessage);
    BOOST_CHECK(s_emitterCall.DebugMessage.empty());
}

BOOST_AUTO_TEST_CASE(ForwardsFormatterLengthFailureToBoundedNotification)
{
    s_emitterCall = {};
    s_emitterCall.FailFormatLength = true;
    ProcessInjectionDiagnosticRecord diagnostic = {};
    diagnostic.ChildPid = 8765;
    diagnostic.Error = ERROR_BAD_EXE_FORMAT;

    SetLastError(ERROR_TIMEOUT);
    const ULONG result = EmitProcessInjectionDiagnostic(
        true, diagnostic, Initialize, Enabled, Classify, Format, Write, Debug);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_ARITHMETIC_OVERFLOW);
    BOOST_CHECK_EQUAL(diagnostic.Error, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(lastError, ERROR_TIMEOUT);
    BOOST_CHECK_EQUAL(s_emitterCall.InitializeCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.EnabledCalls, 2U);
    BOOST_CHECK_EQUAL(s_emitterCall.ClassifyCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.FormatCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.RecordError, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(s_emitterCall.WriteCalls, 1U);
    BOOST_CHECK_EQUAL(s_emitterCall.DebugCalls, 0U);
    BOOST_CHECK_EQUAL(s_emitterCall.Sequence, 123245U);
    BOOST_CHECK_EQUAL(s_emitterCall.FirstWriteLevel, 2);
    BOOST_CHECK(s_emitterCall.FirstMessage ==
        L"BuildXL.ArmInjectionDiagnosticFailure registrationError=0 error=534 childPid=8765");
    BOOST_CHECK(s_emitterCall.Message == s_emitterCall.FirstMessage);
    BOOST_CHECK(s_emitterCall.DebugMessage.empty());
}

BOOST_AUTO_TEST_CASE(PreparesNarrowPayloadOnlyForEligibleEnabledOutcomes)
{
    const std::string prefix = "C:\\" + std::string(1024, 'p');
    for (unsigned value : { 0x7fU, 0x80U, 0xffU })
    {
        const std::string payloadPath =
            prefix + static_cast<char>(value) + "\\DetoursServices.dll";
        const std::wstring expectedPath =
            L"C:\\" + std::wstring(1024, L'p')
            + static_cast<wchar_t>(value) + L"\\DetoursServices.dll";

        for (bool eligible : { false, true })
        {
            for (bool enabled : { false, true })
            {
                BOOST_TEST_CONTEXT("byte " << value << ", eligible " << eligible << ", enabled " << enabled)
                {
                    s_emitterCall = {};
                    s_emitterCall.ProviderIsEnabled = enabled ? TRUE : FALSE;
                    ProcessInjectionDiagnosticRecord diagnostic = {};
                    diagnostic.ChildPid = 9876;
                    diagnostic.PayloadRole = ProcessArchitecture::X64;
                    diagnostic.PayloadPath = payloadPath.c_str();
                    diagnostic.Stage = ProcessInjectionDiagnosticStage::PayloadValidation;
                    diagnostic.Error = ERROR_BAD_EXE_FORMAT;

                    SetLastError(ERROR_TIMEOUT);
                    const ULONG result = EmitProcessInjectionDiagnostic(
                        eligible, diagnostic, Initialize, Enabled, Classify,
                        FormatProcessInjectionDiagnostic, Write, Debug);
                    const DWORD lastError = GetLastError();
                    const bool prepared = eligible && enabled;
                    const bool conversionFailed = prepared && value > 0x7f;

                    BOOST_CHECK_EQUAL(result, conversionFailed ? ERROR_NO_UNICODE_TRANSLATION : ERROR_SUCCESS);
                    BOOST_CHECK_EQUAL(lastError, ERROR_TIMEOUT);
                    BOOST_CHECK_EQUAL(diagnostic.Error, ERROR_BAD_EXE_FORMAT);
                    BOOST_CHECK(diagnostic.PayloadPath == payloadPath.c_str());
                    BOOST_CHECK_EQUAL(s_emitterCall.InitializeCalls, eligible ? 1U : 0U);
                    BOOST_CHECK_EQUAL(s_emitterCall.EnabledCalls, eligible ? (enabled ? 2U : 1U) : 0U);
                    BOOST_CHECK_EQUAL(s_emitterCall.ClassifyCalls, prepared ? 1U : 0U);
                    BOOST_CHECK_EQUAL(s_emitterCall.WriteCalls, prepared ? 1U : 0U);
                    BOOST_CHECK_EQUAL(s_emitterCall.DebugCalls, 0U);
                    BOOST_CHECK_EQUAL(s_emitterCall.Sequence, eligible ? (enabled ? 12325U : 12U) : 0U);
                    BOOST_CHECK_EQUAL(s_emitterCall.FirstWriteLevel, prepared ? (conversionFailed ? 2 : 4) : 0);
                    if (conversionFailed)
                    {
                        BOOST_CHECK(s_emitterCall.FirstMessage ==
                            L"BuildXL.ArmInjectionDiagnosticFailure registrationError=0 error=1113 childPid=9876");
                    }
                    else if (prepared)
                    {
                        BOOST_CHECK(s_emitterCall.FirstMessage.find(
                            L" payloadRole=x64-compatible payloadPath=\"" + expectedPath + L"\"") != std::wstring::npos);
                        BOOST_CHECK(s_emitterCall.FirstMessage.find(L" childPid=9876 ") != std::wstring::npos);
                        BOOST_CHECK(s_emitterCall.FirstMessage.find(
                            L" stage=payload-validation error=193") != std::wstring::npos);
                    }
                    else
                    {
                        BOOST_CHECK(s_emitterCall.FirstMessage.empty());
                    }
                }
            }
        }
    }
}

BOOST_AUTO_TEST_SUITE_END()

// ReleaseProcessInjectionDiagnostics
BOOST_AUTO_TEST_SUITE(ProviderRelease)

namespace
{
    struct FailureCall
    {
        ULONG ReleaseResult = ERROR_SUCCESS;
        ULONG WriteResult = ERROR_SUCCESS;
        unsigned ReleaseCalls = 0;
        unsigned WriteCalls = 0;
        unsigned DebugCalls = 0;
        UCHAR Level = 0;
        bool ShouldBreak = true;
        std::string Sequence;
        std::wstring Message;
        std::wstring DebugMessage;
    };

    FailureCall s_failureCall;

    ULONG WINAPI Release()
    {
        const DWORD error = GetLastError();
        ++s_failureCall.ReleaseCalls;
        s_failureCall.Sequence.append("R");
        SetLastError(error);
        return s_failureCall.ReleaseResult;
    }

    ULONG WINAPI Write(UCHAR level, PCWSTR message)
    {
        ++s_failureCall.WriteCalls;
        s_failureCall.Level = level;
        s_failureCall.Message = message;
        s_failureCall.Sequence.append("W");
        SetLastError(ERROR_INVALID_DATA);
        return s_failureCall.WriteResult;
    }

    void Debug(PCWSTR message, bool shouldBreak)
    {
        ++s_failureCall.DebugCalls;
        s_failureCall.ShouldBreak = shouldBreak;
        s_failureCall.DebugMessage = message;
        s_failureCall.Sequence.append("D");
        SetLastError(ERROR_INVALID_HANDLE);
    }
}

BOOST_AUTO_TEST_CASE(ForwardsProviderReleaseFailureToBoundedNotification)
{
    struct Case
    {
        ULONG ReleaseError;
        ULONG WriteResult;
        unsigned ExpectedWrites;
        unsigned ExpectedDebugCalls;
        PCSTR ExpectedSequence;
        PCWSTR ExpectedMessage;
    };

    const Case cases[] = {
        { ERROR_SUCCESS, ERROR_WRITE_FAULT, 0, 0, "R", L"" },
        { ERROR_INVALID_HANDLE, ERROR_SUCCESS, 1, 0, "RW",
            L"BuildXL.ArmInjectionDiagnosticFailure registrationError=0 error=6 childPid=0" },
        { ERROR_ACCESS_DENIED, ERROR_SUCCESS, 1, 0, "RW",
            L"BuildXL.ArmInjectionDiagnosticFailure registrationError=0 error=5 childPid=0" },
        { ERROR_INVALID_HANDLE, ERROR_WRITE_FAULT, 1, 1, "RWD",
            L"BuildXL.ArmInjectionDiagnosticFailure registrationError=0 error=6 childPid=0" },
    };

    for (const auto& test : cases)
    {
        BOOST_TEST_CONTEXT("release " << test.ReleaseError << ", write " << test.WriteResult)
        {
            s_failureCall = {};
            s_failureCall.ReleaseResult = test.ReleaseError;
            s_failureCall.WriteResult = test.WriteResult;

            SetLastError(ERROR_RETRY);
            ReleaseProcessInjectionDiagnostics(Release, Write, Debug);
            const DWORD lastError = GetLastError();

            BOOST_CHECK_EQUAL(lastError, ERROR_RETRY);
            BOOST_CHECK_EQUAL(s_failureCall.ReleaseCalls, 1);
            BOOST_CHECK_EQUAL(s_failureCall.WriteCalls, test.ExpectedWrites);
            BOOST_CHECK_EQUAL(s_failureCall.DebugCalls, test.ExpectedDebugCalls);
            BOOST_CHECK_EQUAL(s_failureCall.Sequence, test.ExpectedSequence);
            BOOST_CHECK_EQUAL(s_failureCall.Level, test.ExpectedWrites == 0 ? 0 : 2);
            BOOST_CHECK(s_failureCall.Message == test.ExpectedMessage);
            BOOST_CHECK(s_failureCall.DebugMessage == (test.ExpectedDebugCalls == 0 ? L"" : test.ExpectedMessage));
            BOOST_CHECK_EQUAL(s_failureCall.ShouldBreak, test.ExpectedDebugCalls == 0);
        }
    }
}

BOOST_AUTO_TEST_SUITE_END()

BOOST_AUTO_TEST_SUITE_END()
