// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <DetouredProcessInjector.h>
#include <ProcessArchitectureDetector.h>
#include <ProcessInjectionPlanner.h>

#include "DetouredProcessInjectorTestability.h"
#include "DetouredProcessInjectorTestStubs.h"
#include "TestNatives/ProcessArchitectureTestFixture.h"
#include "SuspendedProcessTestFixture.h"

#include <initializer_list>
#include <array>
#include <pathcch.h>
#include <string>
#include <vector>

BOOST_AUTO_TEST_SUITE(DetouredProcessInjectorTests)

namespace
{
    std::string GetCurrentX64PayloadPath()
    {
        HMODULE module = GetModuleHandleW(L"BuildXLTestNatives.dll");
        BOOST_REQUIRE(module != nullptr);

        std::vector<char> path(PATHCCH_MAX_CCH);
        const DWORD length = GetModuleFileNameA(
            module,
            path.data(),
            static_cast<DWORD>(path.size()));

        BOOST_REQUIRE(length != 0);
        BOOST_REQUIRE(length < path.size());
        return std::string(path.data(), length);
    }

    std::string GetX86SystemDllPath()
    {
        std::vector<char> windowsDirectory(PATHCCH_MAX_CCH);
        const UINT length = GetWindowsDirectoryA(
            windowsDirectory.data(),
            static_cast<UINT>(windowsDirectory.size()));

        BOOST_REQUIRE(length != 0);
        BOOST_REQUIRE(length < windowsDirectory.size());
        return std::string(windowsDirectory.data(), length)
            + "\\SysWOW64\\kernel32.dll";
    }
}

BOOST_AUTO_TEST_CASE(UsesProcessArchitectureRoutingOnlyWhenArm64SupportIsComplete)
{
    GUID payloadGuid = {};
    DetouredProcessInjector injector(payloadGuid);

    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");
    BOOST_CHECK(injector.ShouldUseProcessArchitectureRouting(capabilities));

    injector.SetDlls("x86.dll", "x64.dll");
    BOOST_CHECK(!injector.ShouldUseProcessArchitectureRouting(capabilities));

    injector.SetDlls("x86.dll", "x64.dll", "");
    BOOST_CHECK(!injector.ShouldUseProcessArchitectureRouting(capabilities));

    injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_AMD64;
    BOOST_CHECK(!injector.ShouldUseProcessArchitectureRouting(capabilities));

    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = false;
    BOOST_CHECK(!injector.ShouldUseProcessArchitectureRouting(capabilities));
}

BOOST_AUTO_TEST_CASE(ProbesHostOnlyForArm64Payload)
{
    GUID payloadGuid = {};
    const unsigned queriesBefore = DetoursTestUtilities::GetCurrentProcessMachineQueryCountForTesting();

    DetouredProcessInjector injector(payloadGuid);
    injector.SetDlls("x86.dll", "x64.dll");
    injector.SetDlls("x86.dll", "x64.dll", "");
    BOOST_CHECK_EQUAL(DetoursTestUtilities::GetCurrentProcessMachineQueryCountForTesting() - queriesBefore, 0u);

    injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");
    injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");
    BOOST_CHECK_EQUAL(DetoursTestUtilities::GetCurrentProcessMachineQueryCountForTesting() - queriesBefore, 1u);
}

BOOST_AUTO_TEST_CASE(UsesCapturedProcessMachineCapabilitiesForArchitectureRouting)
{
    GUID payloadGuid = {};
    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(payloadGuid, capabilities);
    injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");

    BOOST_CHECK(injector.ShouldUseProcessArchitectureRouting());
}

BOOST_AUTO_TEST_CASE(UsesX64PayloadPathForArm64EcTarget)
{
    GUID payloadGuid = {};
    DetouredProcessInjector injector(payloadGuid);
    injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");

    BOOST_CHECK_EQUAL(
        DetouredProcessInjectorTestability::PayloadPath(injector, ProcessArchitecture::Arm64Ec),
        "x64.dll");
}

BOOST_AUTO_TEST_CASE(BuildsPlannerCapabilitiesFromInjectorState)
{
    GUID payloadGuid = {};
    DetouredProcessInjector injector(payloadGuid);
    injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");

    const ProcessInjectionCapabilities capabilities =
        DetouredProcessInjectorTestability::GetProcessInjectionCapabilities(injector);

    BOOST_CHECK(
        capabilities.InjectorArchitecture
        == ProcessArchitecture::X64);
    BOOST_CHECK(capabilities.Payloads.X86);
    BOOST_CHECK(capabilities.Payloads.X64);
    BOOST_CHECK(capabilities.Payloads.Arm64);
    BOOST_CHECK(!capabilities.ForceRemoteInjection);
    BOOST_CHECK(!capabilities.HasMappingHandle);
    BOOST_CHECK(capabilities.CanApplyMappingLocally);
    BOOST_CHECK(!capabilities.CanUseRemoteInjector);
}

BOOST_AUTO_TEST_CASE(PlansCurrentX64TargetLocally)
{
    GUID payloadGuid = {};
    DetouredProcessInjector injector(payloadGuid);
    injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");

    const ProcessInjectionPlan plan = PlanProcessInjection(
        DetouredProcessInjectorTestability::GetProcessInjectionCapabilities(injector),
        ProcessArchitecture::X64);

    BOOST_CHECK(plan.Route == ProcessInjectionRoute::Local);
    BOOST_CHECK(plan.RequiredPayload == ProcessArchitecture::X64);
    BOOST_CHECK_EQUAL(plan.Error, ERROR_SUCCESS);
}

BOOST_AUTO_TEST_CASE(PropagatesRejectedPlannerResult)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    GUID payloadGuid = {};
    ProcessMachineCapabilities processMachineCapabilities = {};
    processMachineCapabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    processMachineCapabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(
        payloadGuid,
        processMachineCapabilities);
    const std::string x64PayloadPath = GetCurrentX64PayloadPath();
    injector.SetDlls(
        "x86.dll",
        x64PayloadPath.c_str(),
        "arm64.dll");

    ProcessInjectionCapabilities injectionCapabilities =
        DetouredProcessInjectorTestability::GetProcessInjectionCapabilities(injector);
    injectionCapabilities.ForceRemoteInjection = true;
    injectionCapabilities.CanUseRemoteInjector = false;

    BOOST_CHECK_EQUAL(
        DetouredProcessInjectorTestability::InjectProcess(
            injector,
            GetCurrentProcess(),
            GetCurrentProcessId(),
            false,
            injectionCapabilities),
        ERROR_INVALID_FUNCTION);
}

BOOST_AUTO_TEST_CASE(ExecutesRemotePlannerRoute)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    GUID payloadGuid = {};
    ProcessMachineCapabilities processMachineCapabilities = {};
    processMachineCapabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    processMachineCapabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(
        payloadGuid,
        processMachineCapabilities);
    const std::string x64PayloadPath = GetCurrentX64PayloadPath();
    injector.SetDlls(
        "x86.dll",
        x64PayloadPath.c_str(),
        "arm64.dll");

    ProcessInjectionCapabilities injectionCapabilities =
        DetouredProcessInjectorTestability::GetProcessInjectionCapabilities(injector);
    injectionCapabilities.InjectorArchitecture =
        ProcessArchitecture::Arm64;
    injectionCapabilities.CanApplyMappingLocally = false;
    injectionCapabilities.CanUseRemoteInjector = true;

    BOOST_CHECK_EQUAL(
        DetouredProcessInjectorTestability::InjectProcess(
            injector,
            GetCurrentProcess(),
            GetCurrentProcessId(),
            false,
            injectionCapabilities),
        ERROR_RETRY);
}

BOOST_AUTO_TEST_CASE(DefersNonX86ChildFromX86InjectorToBroker)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    GUID payloadGuid = {};
    ProcessMachineCapabilities processMachineCapabilities = {};
    processMachineCapabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    processMachineCapabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(
        payloadGuid,
        processMachineCapabilities);
    injector.SetDlls("x86.dll", "", "arm64.dll");

    unique_handle<nullptr> processHandle(
        OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION,
            FALSE,
            GetCurrentProcessId()));
    BOOST_REQUIRE(processHandle.isValid());
    BOOST_REQUIRE(!DetouredProcessInjector::isWow64Process(processHandle.get()));

    const ProcessArchitectureResult classification =
        GetProcessArchitecture(processHandle.get());
    BOOST_REQUIRE_MESSAGE(
        classification.Status == ProcessArchitectureDetectionStatus::MainImageQueryFailed,
        "Expected an image query failure, got status " << static_cast<unsigned>(classification.Status)
            << " (Win32 error " << classification.Error << ")");
    BOOST_REQUIRE(classification.Error != ERROR_SUCCESS);

    ProcessInjectionCapabilities injectionCapabilities =
        DetouredProcessInjectorTestability::GetProcessInjectionCapabilities(injector);
    injectionCapabilities.InjectorArchitecture = ProcessArchitecture::X86;
    injectionCapabilities.CanApplyMappingLocally = false;
    injectionCapabilities.CanUseRemoteInjector = true;

    BOOST_CHECK_EQUAL(
        DetouredProcessInjectorTestability::InjectProcess(
            injector,
            processHandle.get(),
            GetCurrentProcessId(),
            false,
            injectionCapabilities),
        ERROR_RETRY);
    BOOST_CHECK_EQUAL(
        DetouredProcessInjectorTestability::InjectProcess(
            injector,
            GetCurrentProcess(),
            GetCurrentProcessId(),
            false,
            injectionCapabilities),
        ERROR_RETRY);

    injectionCapabilities.CanUseRemoteInjector = false;
    BOOST_CHECK_EQUAL(
        DetouredProcessInjectorTestability::InjectProcess(
            injector,
            processHandle.get(),
            GetCurrentProcessId(),
            false,
            injectionCapabilities),
        ERROR_INVALID_FUNCTION);

    injectionCapabilities.InjectorArchitecture = ProcessArchitecture::X64;
    injectionCapabilities.CanApplyMappingLocally = true;
    injectionCapabilities.CanUseRemoteInjector = true;
    BOOST_CHECK_EQUAL(
        DetouredProcessInjectorTestability::InjectProcess(
            injector,
            processHandle.get(),
            GetCurrentProcessId(),
            false,
            injectionCapabilities),
        classification.Error);
    BOOST_CHECK_EQUAL(
        DetouredProcessInjectorTestability::InjectProcess(
            injector,
            GetCurrentProcess(),
            GetCurrentProcessId(),
            false,
            injectionCapabilities),
        ERROR_MOD_NOT_FOUND);

    processMachineCapabilities.NativeMachine = IMAGE_FILE_MACHINE_AMD64;
    DetouredProcessInjector ineligibleInjector(
        payloadGuid,
        processMachineCapabilities);
    ineligibleInjector.SetDlls("x86.dll", "", "arm64.dll");
    injectionCapabilities.InjectorArchitecture = ProcessArchitecture::X86;
    injectionCapabilities.CanApplyMappingLocally = false;
    BOOST_CHECK_EQUAL(
        DetouredProcessInjectorTestability::InjectProcess(
            ineligibleInjector,
            processHandle.get(),
            GetCurrentProcessId(),
            false,
            injectionCapabilities),
        ERROR_INVALID_FUNCTION);
}

BOOST_AUTO_TEST_CASE(ExecutesLocalPlannerRoute)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    GUID payloadGuid = {};
    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(payloadGuid, capabilities);
    const std::string x64PayloadPath = GetCurrentX64PayloadPath();
    injector.SetDlls(
        "x86.dll",
        x64PayloadPath.c_str(),
        "arm64.dll");

    BOOST_CHECK_EQUAL(
        injector.InjectProcess(GetCurrentProcess(), GetCurrentProcessId(), false),
        ERROR_BAD_EXE_FORMAT);
}

BOOST_AUTO_TEST_CASE(ForwardsClassifiedLocalX64Arguments)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    GUID payloadGuid = {};
    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(payloadGuid, capabilities);
    const std::string x64PayloadPath = GetCurrentX64PayloadPath();
    injector.SetDlls("x86.dll", x64PayloadPath.c_str(), "arm64.dll");

    unique_handle<nullptr> processHandle(
        OpenProcess(
            PROCESS_QUERY_INFORMATION | PROCESS_VM_READ,
            FALSE,
            GetCurrentProcessId()));
    BOOST_REQUIRE(processHandle.isValid());
    BOOST_REQUIRE(processHandle.get() != GetCurrentProcess());

    const HMODULE expectedImageBase = GetModuleHandleW(nullptr);
    BOOST_REQUIRE(expectedImageBase != nullptr);

    for (const bool inheritedHandles : {false, true})
    {
        DetouredProcessInjectorTestStubs::ResetLocalInjectionCall();
        BOOST_CHECK_EQUAL(
            injector.InjectProcess(processHandle.get(), GetCurrentProcessId(), inheritedHandles),
            ERROR_BAD_EXE_FORMAT);

        const DetouredProcessInjectorTestStubs::LocalInjectionCall& call =
            DetouredProcessInjectorTestStubs::GetLocalInjectionCall();
        BOOST_REQUIRE_EQUAL(call.CallCount, 1U);
        BOOST_CHECK(call.ProcessHandle == processHandle.get());
        BOOST_CHECK_EQUAL(call.InheritedHandles, inheritedHandles);
        BOOST_CHECK(call.HasDllArgument);
        BOOST_CHECK_EQUAL(call.DllPath, x64PayloadPath);
        BOOST_CHECK(call.ImageBase == expectedImageBase);
        BOOST_CHECK_EQUAL(call.TargetMachine, IMAGE_FILE_MACHINE_AMD64);
    }
}

BOOST_AUTO_TEST_CASE(ForwardsClassifiedLocalX86Arguments)
{
    GUID payloadGuid = {};
    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(payloadGuid, capabilities);
    const std::string x86PayloadPath = GetX86SystemDllPath();
    const std::string x64PayloadPath = GetCurrentX64PayloadPath();
    injector.SetDlls(
        x86PayloadPath.c_str(),
        x64PayloadPath.c_str(),
        "arm64.dll");

    DetoursTestUtilities::SuspendedProcess process(
        DetoursTestUtilities::GetX86CommandPromptPath());
    BOOST_REQUIRE_MESSAGE(
        process.WasCreated(),
        "CreateProcessW failed with error " << GetLastError());

    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery(
        process.ProcessId(), IMAGE_FILE_MACHINE_I386);
    const ProcessArchitectureResult classification =
        GetProcessArchitecture(process.ProcessHandle());
    BOOST_REQUIRE(
        classification.Status == ProcessArchitectureDetectionStatus::Succeeded);
    BOOST_REQUIRE_EQUAL(classification.Error, ERROR_SUCCESS);
    BOOST_REQUIRE(classification.Architecture == ProcessArchitecture::X86);
    BOOST_REQUIRE(classification.ImageBase != nullptr);
    const HMODULE injectorImageBase = GetModuleHandleW(nullptr);
    BOOST_REQUIRE(injectorImageBase != nullptr);
    BOOST_REQUIRE(classification.ImageBase != injectorImageBase);

    for (const bool inheritedHandles : {false, true})
    {
        DetouredProcessInjectorTestStubs::ResetLocalInjectionCall();
        BOOST_CHECK_EQUAL(
            injector.InjectProcess(process.ProcessHandle(), process.ProcessId(), inheritedHandles),
            ERROR_BAD_EXE_FORMAT);

        const DetouredProcessInjectorTestStubs::LocalInjectionCall& call =
            DetouredProcessInjectorTestStubs::GetLocalInjectionCall();
        BOOST_REQUIRE_EQUAL(call.CallCount, 1U);
        BOOST_CHECK(call.ProcessHandle == process.ProcessHandle());
        BOOST_CHECK_EQUAL(call.InheritedHandles, inheritedHandles);
        BOOST_CHECK(call.HasDllArgument);
        BOOST_CHECK_EQUAL(call.DllPath, x86PayloadPath);
        BOOST_CHECK(call.ImageBase == classification.ImageBase);
        BOOST_CHECK_EQUAL(call.TargetMachine, IMAGE_FILE_MACHINE_I386);
    }
}

BOOST_AUTO_TEST_CASE(ForcesNonInheritedHandlesAtBrokerPidEntry)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    GUID payloadGuid = {};
    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(payloadGuid, capabilities);
    injector.Init(
        INVALID_HANDLE_VALUE,
        INVALID_HANDLE_VALUE,
        0,
        nullptr,
        0,
        nullptr);
    const std::string x64PayloadPath = GetCurrentX64PayloadPath();
    injector.SetDlls("x86.dll", x64PayloadPath.c_str(), "arm64.dll");

    for (const bool requesterInheritedHandles : {false, true})
    {
        DetouredProcessInjectorTestStubs::ResetLocalInjectionCall();
        BOOST_CHECK_EQUAL(
            DetouredProcessInjector_Inject(
                &injector,
                GetCurrentProcessId(),
                requesterInheritedHandles),
            ERROR_BAD_EXE_FORMAT);

        const DetouredProcessInjectorTestStubs::LocalInjectionCall& call =
            DetouredProcessInjectorTestStubs::GetLocalInjectionCall();
        BOOST_REQUIRE_EQUAL(call.CallCount, 1U);
        BOOST_CHECK_EQUAL(call.InheritedHandles, false);
    }
}

BOOST_AUTO_TEST_CASE(UsesArchitectureAwarePolicyAtBrokerPidEntry)
{
    const DWORD processId = GetCurrentProcessId();
    BOOST_CHECK_EQUAL(
        DetouredProcessInjector_Inject(nullptr, processId, false),
        ERROR_INVALID_PARAMETER);

    GUID payloadGuid = {};
    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(payloadGuid, capabilities);
    BOOST_CHECK_EQUAL(
        DetouredProcessInjector_Inject(&injector, processId, false),
        ERROR_INVALID_FUNCTION);
    injector.Init(
        INVALID_HANDLE_VALUE,
        INVALID_HANDLE_VALUE,
        0,
        nullptr,
        0,
        nullptr);

    const std::string x64PayloadPath = GetCurrentX64PayloadPath();
    const std::string missingPayloadPath = x64PayloadPath + ".missing";
    BOOST_REQUIRE(
        GetFileAttributesA(missingPayloadPath.c_str())
        == INVALID_FILE_ATTRIBUTES);

    capabilities.NativeMachine = IMAGE_FILE_MACHINE_AMD64;
    DetouredProcessInjector ineligibleInjector(payloadGuid, capabilities);
    ineligibleInjector.Init(
        INVALID_HANDLE_VALUE,
        INVALID_HANDLE_VALUE,
        0,
        nullptr,
        0,
        nullptr);
    ineligibleInjector.SetDlls("x86.dll", missingPayloadPath.c_str(), "arm64.dll");
    BOOST_CHECK_EQUAL(
        DetouredProcessInjector_Inject(&ineligibleInjector, processId, false),
        ERROR_INVALID_FUNCTION);

    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    injector.SetDlls("x86.dll", x64PayloadPath.c_str(), "arm64.dll");
    BOOST_CHECK_EQUAL(
        DetouredProcessInjector_Inject(&injector, processId, false),
        ERROR_BAD_EXE_FORMAT);
    injector.SetDlls("x86.dll", missingPayloadPath.c_str(), "arm64.dll");
    BOOST_CHECK_EQUAL(
        DetouredProcessInjector_Inject(&injector, processId, false),
        ERROR_MOD_NOT_FOUND);
}

BOOST_AUTO_TEST_CASE(PropagatesEligibleChildClassificationFailure)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;
    GUID payloadGuid = {};
    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(payloadGuid, capabilities);
    injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");

    unique_handle<nullptr> processHandle(
        OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION,
            FALSE,
            GetCurrentProcessId()));
    BOOST_REQUIRE(processHandle.isValid());

    const ProcessArchitectureResult classification =
        GetProcessArchitecture(processHandle.get());
    BOOST_REQUIRE_MESSAGE(
        classification.Status == ProcessArchitectureDetectionStatus::MainImageQueryFailed,
        "Expected an image query failure, got status " << static_cast<unsigned>(classification.Status)
            << " (Win32 error " << classification.Error << ")");
    BOOST_REQUIRE(classification.Error != ERROR_SUCCESS);

    BOOST_CHECK_EQUAL(
        injector.InjectProcess(processHandle.get(), GetCurrentProcessId(), false),
        classification.Error);
}

BOOST_AUTO_TEST_CASE(RejectsMissingSelectedX64Payload)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    GUID payloadGuid = {};
    ProcessMachineCapabilities capabilities = {};
    capabilities.NativeMachine = IMAGE_FILE_MACHINE_ARM64;
    capabilities.SupportsProcessMachineTypeInfo = true;

    DetouredProcessInjector injector(payloadGuid, capabilities);
    const std::string arm64PayloadPath = GetCurrentX64PayloadPath();
    // A nonempty ARM64 slot activates routing; the X64 child must still select the empty X64 slot.
    injector.SetDlls(
        "x86.dll",
        "",
        arm64PayloadPath.c_str());

    BOOST_CHECK_EQUAL(
        injector.InjectProcess(GetCurrentProcess(), GetCurrentProcessId(), false),
        ERROR_MOD_NOT_FOUND);
}

BOOST_AUTO_TEST_CASE(ReportsOutcomesOnlyForArchitectureEligibleInjectors)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    struct EligibilityCase
    {
        PCSTR Name;
        ProcessMachineCapabilities Host;
        bool ThreePaths;
        bool HasArmPayload;
        bool Eligible;
    };

    const std::array<EligibilityCase, 5> eligibilityCases = {{
        { "complete", { IMAGE_FILE_MACHINE_ARM64, true }, true, true, true },
        { "x64 host", { IMAGE_FILE_MACHINE_AMD64, true }, true, true, false },
        { "old path block", { IMAGE_FILE_MACHINE_ARM64, true }, false, true, false },
        { "no ARM payload", { IMAGE_FILE_MACHINE_ARM64, true }, true, false, false },
        { "no machine API", { IMAGE_FILE_MACHINE_ARM64, false }, true, true, false },
    }};
    enum class Attempt
    {
        ClassificationFailure,
        PayloadFailure,
        PlanningFailure,
        LocalWithValidPayload,
        Remote,
        BrokerDeferral,
        BrokerUnavailable,
    };

    const std::string x64PayloadPath = GetCurrentX64PayloadPath();
    const std::string missingPayloadPath = x64PayloadPath + ".missing";
    BOOST_REQUIRE(GetFileAttributesA(missingPayloadPath.c_str()) == INVALID_FILE_ATTRIBUTES);
    unique_handle<nullptr> limitedProcess(
        OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, GetCurrentProcessId()));
    BOOST_REQUIRE(limitedProcess.isValid());
    const ProcessArchitectureResult failedClassification =
        GetProcessArchitecture(limitedProcess.get());
    BOOST_REQUIRE_MESSAGE(
        failedClassification.Status == ProcessArchitectureDetectionStatus::MainImageQueryFailed,
        "Expected an image query failure, got status " << static_cast<unsigned>(failedClassification.Status)
            << " (Win32 error " << failedClassification.Error << ")");
    BOOST_REQUIRE(failedClassification.Error != ERROR_SUCCESS);
    constexpr DWORD suppliedPid = 87654321;
    BOOST_REQUIRE(suppliedPid != GetCurrentProcessId());

    for (const EligibilityCase& eligibility : eligibilityCases)
    {
        for (Attempt attempt : {
                Attempt::ClassificationFailure, Attempt::PayloadFailure, Attempt::PlanningFailure,
                Attempt::LocalWithValidPayload, Attempt::Remote, Attempt::BrokerDeferral, Attempt::BrokerUnavailable })
        {
            BOOST_TEST_CONTEXT(eligibility.Name << ", attempt " << static_cast<unsigned>(attempt))
            {
                const bool deferred = attempt == Attempt::BrokerDeferral || attempt == Attempt::BrokerUnavailable;
                GUID payloadGuid = {};
                DetouredProcessInjector injector(payloadGuid, eligibility.Host);
                // Only the local route validates and injects the selected payload.
                const std::string& selectedPath = attempt == Attempt::LocalWithValidPayload
                    ? x64PayloadPath : missingPayloadPath;
                if (eligibility.ThreePaths)
                {
                    injector.SetDlls("x86.dll", selectedPath.c_str(), eligibility.HasArmPayload ? "arm64.dll" : "");
                }
                else
                {
                    injector.SetDlls("x86.dll", selectedPath.c_str());
                }

                ProcessInjectionCapabilities capabilities =
                    DetouredProcessInjectorTestability::GetProcessInjectionCapabilities(injector);
                const bool suppliedCapabilities = deferred
                    || attempt == Attempt::PlanningFailure || attempt == Attempt::Remote;
                if (deferred)
                {
                    capabilities.InjectorArchitecture = ProcessArchitecture::X86;
                    capabilities.CanApplyMappingLocally = false;
                }
                capabilities.ForceRemoteInjection = attempt == Attempt::PlanningFailure || attempt == Attempt::Remote;
                capabilities.CanUseRemoteInjector = attempt == Attempt::Remote || attempt == Attempt::BrokerDeferral;
                const HANDLE processHandle = deferred || attempt == Attempt::ClassificationFailure
                    ? limitedProcess.get() : GetCurrentProcess();
                DWORD expectedError = ERROR_BAD_EXE_FORMAT;
                PCWSTR stage = L"injection";
                PCWSTR route = L"local";
                PCWSTR validation = L"succeeded validationError=0";
                switch (attempt)
                {
                case Attempt::ClassificationFailure:
                    expectedError = failedClassification.Error;
                    stage = L"classification";
                    route = L"not-planned";
                    break;
                case Attempt::PayloadFailure:
                    expectedError = ERROR_MOD_NOT_FOUND;
                    stage = L"payload-validation";
                    validation = L"path-missing validationError=126";
                    break;
                case Attempt::PlanningFailure:
                    expectedError = ERROR_INVALID_FUNCTION;
                    stage = L"planning";
                    route = L"rejected";
                    validation = L"unavailable validationError=unavailable";
                    break;
                case Attempt::Remote:
                    expectedError = ERROR_RETRY;
                    route = L"broker";
                    validation = L"unavailable validationError=unavailable";
                    break;
                case Attempt::BrokerDeferral:
                case Attempt::BrokerUnavailable:
                    expectedError = attempt == Attempt::BrokerDeferral ? ERROR_RETRY : ERROR_INVALID_FUNCTION;
                    stage = L"broker-deferral";
                    route = L"broker-deferred";
                    break;
                case Attempt::LocalWithValidPayload:
                    break;
                }

                DetouredProcessInjectorTestStubs::ResetDiagnosticCall(TRUE);
                SetLastError(ERROR_TIMEOUT);
                const DWORD result = suppliedCapabilities
                    ? DetouredProcessInjectorTestability::InjectProcess(injector, processHandle, suppliedPid, false, capabilities)
                    : injector.InjectProcess(processHandle, suppliedPid, false);
                const DWORD lastError = GetLastError();
                const auto& call = DetouredProcessInjectorTestStubs::GetDiagnosticCall();

                BOOST_CHECK_EQUAL(result, eligibility.Eligible ? expectedError : ERROR_INVALID_FUNCTION);
                BOOST_CHECK_EQUAL(call.InitializeCalls, eligibility.Eligible ? 1U : 0U);
                BOOST_CHECK_EQUAL(call.EnabledCalls, eligibility.Eligible ? 2U : 0U);
                BOOST_CHECK_EQUAL(call.WriteCalls, eligibility.Eligible ? 1U : 0U);
                BOOST_CHECK_EQUAL(call.DebugCalls, 0U);
                if (eligibility.Eligible)
                {
                    BOOST_CHECK_EQUAL(lastError, call.IncomingLastError);
                    BOOST_CHECK_EQUAL(call.WriteLevel, 4);
                    BOOST_CHECK(call.Message.find(L" hostMachine=43620 machineInfo=1 ") != std::wstring::npos);
                    BOOST_CHECK(call.Message.find(L" childPid=87654321 ") != std::wstring::npos);
                    BOOST_CHECK(call.Message.find(L" route=" + std::wstring(route)) != std::wstring::npos);
                    BOOST_CHECK(call.Message.find(
                        L" stage=" + std::wstring(stage) + L" error=" + std::to_wstring(expectedError)) != std::wstring::npos);
                    if (deferred)
                    {
                        BOOST_CHECK(call.Message.find(L" childClass=deferred childStatus=deferred ") != std::wstring::npos);
                        BOOST_CHECK(call.Message.find(
                            L" payloadRole=deferred payloadPath=\"deferred\" validation=deferred ") != std::wstring::npos);
                    }
                    else if (attempt == Attempt::ClassificationFailure)
                    {
                        BOOST_CHECK(call.Message.find(
                            L" childStatus=main-image-query-failed childError=" + std::to_wstring(expectedError)) != std::wstring::npos);
                        BOOST_CHECK(call.Message.find(L" payloadRole=unavailable ") != std::wstring::npos);
                    }
                    else
                    {
                        BOOST_CHECK(call.Message.find(L" childClass=x64 childStatus=succeeded ") != std::wstring::npos);
                        BOOST_CHECK(call.Message.find(
                            L" payloadRole=x64-compatible payloadPath=\""
                            + std::wstring(selectedPath.cbegin(), selectedPath.cend()) + L"\"") != std::wstring::npos);
                        BOOST_CHECK(call.Message.find(
                            L" validation=" + std::wstring(validation) + L" ") != std::wstring::npos);
                    }
                }
                else
                {
                    BOOST_CHECK(call.Message.empty());
                }
            }
        }
    }
    DetouredProcessInjectorTestStubs::ResetDiagnosticCall();
}

BOOST_AUTO_TEST_CASE(ReportsEligibleProcessOpenFailureWithoutChangingError)
{
    unique_handle<nullptr> missingProcess(OpenProcess(PROCESS_ALL_ACCESS, FALSE, 0));
    const DWORD openError = GetLastError();
    BOOST_REQUIRE(!missingProcess.isValid());
    BOOST_REQUIRE(openError != ERROR_SUCCESS);

    for (bool eligible : { false, true })
    {
        BOOST_TEST_CONTEXT("eligible " << eligible)
        {
            GUID payloadGuid = {};
            ProcessMachineCapabilities host = {};
            host.NativeMachine = eligible ? IMAGE_FILE_MACHINE_ARM64 : IMAGE_FILE_MACHINE_AMD64;
            host.SupportsProcessMachineTypeInfo = true;
            DetouredProcessInjector injector(payloadGuid, host);
            injector.Init(INVALID_HANDLE_VALUE, INVALID_HANDLE_VALUE, 0, nullptr, 0, nullptr);
            injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");

            DetouredProcessInjectorTestStubs::ResetLocalInjectionCall();
            DetouredProcessInjectorTestStubs::ResetDiagnosticCall(TRUE);
            SetLastError(ERROR_TIMEOUT);
            const DWORD result = DetouredProcessInjector_Inject(&injector, 0, false);
            const DWORD lastError = GetLastError();
            const auto& call = DetouredProcessInjectorTestStubs::GetDiagnosticCall();

            BOOST_CHECK_EQUAL(result, openError);
            BOOST_CHECK_EQUAL(lastError, openError);
            BOOST_CHECK_EQUAL(DetouredProcessInjectorTestStubs::GetLocalInjectionCall().CallCount, 0U);
            BOOST_CHECK_EQUAL(call.InitializeCalls, eligible ? 1U : 0U);
            BOOST_CHECK_EQUAL(call.EnabledCalls, eligible ? 2U : 0U);
            BOOST_CHECK_EQUAL(call.WriteCalls, eligible ? 1U : 0U);
            BOOST_CHECK_EQUAL(call.DebugCalls, 0U);
            if (eligible)
            {
                BOOST_CHECK_EQUAL(call.IncomingLastError, openError);
                BOOST_CHECK_EQUAL(call.WriteLevel, 4);
                BOOST_CHECK(call.Message.find(L" childPid=0 ") != std::wstring::npos);
                BOOST_CHECK(call.Message.find(L" childClass=unavailable childStatus=unavailable ") != std::wstring::npos);
                BOOST_CHECK(call.Message.find(L" payloadRole=unavailable payloadPath=\"unavailable\" ") != std::wstring::npos);
                BOOST_CHECK(call.Message.find(
                    L" route=not-planned stage=process-open error=" + std::to_wstring(openError)) != std::wstring::npos);
            }
            else
            {
                BOOST_CHECK(call.Message.empty());
            }
        }
    }
    DetouredProcessInjectorTestStubs::ResetDiagnosticCall();
}

BOOST_AUTO_TEST_CASE(PreservesInjectionOutcomeAfterDiagnosticRegistrationFailure)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    GUID payloadGuid = {};
    ProcessMachineCapabilities host = { IMAGE_FILE_MACHINE_ARM64, true };
    DetouredProcessInjector injector(payloadGuid, host);
    const std::string missingPayloadPath = GetCurrentX64PayloadPath() + ".missing";
    BOOST_REQUIRE(GetFileAttributesA(missingPayloadPath.c_str()) == INVALID_FILE_ATTRIBUTES);
    injector.SetDlls("x86.dll", missingPayloadPath.c_str(), "arm64.dll");

    auto& call = DetouredProcessInjectorTestStubs::ResetDiagnosticCall(TRUE);
    call.RegistrationError = ERROR_ACCESS_DENIED;
    SetLastError(ERROR_TIMEOUT);
    const DWORD result = injector.InjectProcess(GetCurrentProcess(), 24680, false);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_MOD_NOT_FOUND);
    BOOST_CHECK_EQUAL(lastError, call.IncomingLastError);
    BOOST_CHECK_EQUAL(call.InitializeCalls, 1U);
    BOOST_CHECK_EQUAL(call.EnabledCalls, 0U);
    BOOST_CHECK_EQUAL(call.WriteCalls, 1U);
    BOOST_CHECK_EQUAL(call.DebugCalls, 1U);
    BOOST_CHECK_EQUAL(call.WriteLevel, 2);
    BOOST_CHECK(!call.ShouldBreak);
    BOOST_CHECK(call.Message ==
        L"BuildXL.ArmInjectionDiagnosticFailure registrationError=5 error=0 childPid=24680");
    BOOST_CHECK(call.DebugMessage == call.Message);
    DetouredProcessInjectorTestStubs::ResetDiagnosticCall();
}

BOOST_AUTO_TEST_CASE(PreservesInjectionOutcomeAfterDiagnosticWriteFailure)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery;

    const std::string missingPayloadPath = GetCurrentX64PayloadPath() + ".missing";
    BOOST_REQUIRE(GetFileAttributesA(missingPayloadPath.c_str()) == INVALID_FILE_ATTRIBUTES);
    for (bool failureNoticeFails : { false, true })
    {
        BOOST_TEST_CONTEXT("short write fails " << failureNoticeFails)
        {
            GUID payloadGuid = {};
            ProcessMachineCapabilities host = { IMAGE_FILE_MACHINE_ARM64, true };
            DetouredProcessInjector injector(payloadGuid, host);
            injector.SetDlls("x86.dll", missingPayloadPath.c_str(), "arm64.dll");
            auto& call = DetouredProcessInjectorTestStubs::ResetDiagnosticCall(TRUE);
            call.WriteResult = ERROR_WRITE_FAULT;
            call.FailureWriteResult = failureNoticeFails ? ERROR_INVALID_DATA : ERROR_SUCCESS;

            SetLastError(ERROR_TIMEOUT);
            const DWORD result = injector.InjectProcess(GetCurrentProcess(), 35790, false);
            const DWORD lastError = GetLastError();

            BOOST_CHECK_EQUAL(result, ERROR_MOD_NOT_FOUND);
            BOOST_CHECK_EQUAL(lastError, call.IncomingLastError);
            BOOST_CHECK_EQUAL(call.InitializeCalls, 1U);
            BOOST_CHECK_EQUAL(call.EnabledCalls, 2U);
            BOOST_CHECK_EQUAL(call.WriteCalls, 2U);
            BOOST_CHECK_EQUAL(call.DebugCalls, failureNoticeFails ? 1U : 0U);
            BOOST_CHECK_EQUAL(call.FirstWriteLevel, 4);
            BOOST_CHECK_EQUAL(call.WriteLevel, 2);
            BOOST_CHECK(call.FirstMessage.find(L" childPid=35790 ") != std::wstring::npos);
            BOOST_CHECK(call.FirstMessage.find(L" stage=payload-validation error=126") != std::wstring::npos);
            BOOST_CHECK(call.Message ==
                L"BuildXL.ArmInjectionDiagnosticFailure registrationError=0 error=29 childPid=35790");
            if (failureNoticeFails)
            {
                BOOST_CHECK(!call.ShouldBreak);
                BOOST_CHECK(call.DebugMessage == call.Message);
            }
            else
            {
                BOOST_CHECK(call.DebugMessage.empty());
            }
        }
    }
    DetouredProcessInjectorTestStubs::ResetDiagnosticCall();
}

BOOST_AUTO_TEST_CASE(PreservesProcessOpenFailureAcrossDiagnosticFaults)
{
    unique_handle<nullptr> missingProcess(OpenProcess(PROCESS_ALL_ACCESS, FALSE, 0));
    const DWORD openError = GetLastError();
    BOOST_REQUIRE(!missingProcess.isValid());
    BOOST_REQUIRE(openError != ERROR_SUCCESS);

    for (bool registrationFails : { false, true })
    {
        BOOST_TEST_CONTEXT("registration fails " << registrationFails)
        {
            GUID payloadGuid = {};
            ProcessMachineCapabilities host = { IMAGE_FILE_MACHINE_ARM64, true };
            DetouredProcessInjector injector(payloadGuid, host);
            injector.Init(INVALID_HANDLE_VALUE, INVALID_HANDLE_VALUE, 0, nullptr, 0, nullptr);
            injector.SetDlls("x86.dll", "x64.dll", "arm64.dll");
            auto& call = DetouredProcessInjectorTestStubs::ResetDiagnosticCall(TRUE);
            call.RegistrationError = registrationFails ? ERROR_ACCESS_DENIED : ERROR_SUCCESS;
            call.WriteResult = registrationFails ? ERROR_SUCCESS : ERROR_WRITE_FAULT;
            call.FailureWriteResult = ERROR_INVALID_DATA;

            SetLastError(ERROR_TIMEOUT);
            const DWORD result = DetouredProcessInjector_Inject(&injector, 0, false);
            const DWORD lastError = GetLastError();

            BOOST_CHECK_EQUAL(result, openError);
            BOOST_CHECK_EQUAL(lastError, openError);
            BOOST_CHECK_EQUAL(call.IncomingLastError, openError);
            BOOST_CHECK_EQUAL(call.InitializeCalls, 1U);
            BOOST_CHECK_EQUAL(call.EnabledCalls, registrationFails ? 0U : 2U);
            BOOST_CHECK_EQUAL(call.WriteCalls, registrationFails ? 1U : 2U);
            BOOST_CHECK_EQUAL(call.DebugCalls, 1U);
            BOOST_CHECK_EQUAL(call.FirstWriteLevel, registrationFails ? 2 : 4);
            BOOST_CHECK_EQUAL(call.WriteLevel, 2);
            BOOST_CHECK(!call.ShouldBreak);
            BOOST_CHECK(call.Message == (registrationFails
                ? L"BuildXL.ArmInjectionDiagnosticFailure registrationError=5 error=0 childPid=0"
                : L"BuildXL.ArmInjectionDiagnosticFailure registrationError=0 error=29 childPid=0"));
            BOOST_CHECK(call.DebugMessage == call.Message);
            if (!registrationFails)
            {
                BOOST_CHECK(call.FirstMessage.find(
                    L" route=not-planned stage=process-open error=" + std::to_wstring(openError)) != std::wstring::npos);
            }
        }
    }
    DetouredProcessInjectorTestStubs::ResetDiagnosticCall();
}

BOOST_AUTO_TEST_CASE(ForwardsBrokerChildPidIntoInjectionDiagnostic)
{
    DetoursTestUtilities::SuspendedProcess process(
        DetoursTestUtilities::GetX86CommandPromptPath());
    BOOST_REQUIRE_MESSAGE(process.WasCreated(), "CreateProcessW failed with error " << GetLastError());
    const DWORD childPid = process.ProcessId();
    BOOST_REQUIRE(childPid != 0);
    BOOST_REQUIRE(childPid != GetCurrentProcessId());
    const DetoursTestUtilities::ScopedProcessMachineQuery machineQuery(
        childPid, IMAGE_FILE_MACHINE_I386);
    const std::string x86PayloadPath = GetX86SystemDllPath();
    const std::string x64PayloadPath = GetCurrentX64PayloadPath();
    GUID payloadGuid = {};
    ProcessMachineCapabilities host = { IMAGE_FILE_MACHINE_ARM64, true };
    DetouredProcessInjector injector(payloadGuid, host);
    injector.Init(INVALID_HANDLE_VALUE, INVALID_HANDLE_VALUE, 0, nullptr, 0, nullptr);
    injector.SetDlls(x86PayloadPath.c_str(), x64PayloadPath.c_str(), "arm64.dll");
    DetouredProcessInjectorTestStubs::ResetLocalInjectionCall();
    DetouredProcessInjectorTestStubs::ResetDiagnosticCall(TRUE);

    SetLastError(ERROR_TIMEOUT);
    const DWORD result = DetouredProcessInjector_Inject(&injector, childPid, true);
    const DWORD lastError = GetLastError();
    const auto& call = DetouredProcessInjectorTestStubs::GetDiagnosticCall();
    const auto& local = DetouredProcessInjectorTestStubs::GetLocalInjectionCall();

    BOOST_CHECK_EQUAL(result, ERROR_BAD_EXE_FORMAT);
    BOOST_CHECK_EQUAL(lastError, call.IncomingLastError);
    BOOST_CHECK_EQUAL(local.CallCount, 1U);
    BOOST_CHECK_EQUAL(local.InheritedHandles, false);
    BOOST_CHECK_EQUAL(local.TargetMachine, IMAGE_FILE_MACHINE_I386);
    BOOST_CHECK_EQUAL(call.InitializeCalls, 1U);
    BOOST_CHECK_EQUAL(call.EnabledCalls, 2U);
    BOOST_CHECK_EQUAL(call.WriteCalls, 1U);
    BOOST_CHECK_EQUAL(call.DebugCalls, 0U);
    BOOST_CHECK_EQUAL(call.WriteLevel, 4);
    BOOST_CHECK(call.Message.find(L" childPid=" + std::to_wstring(childPid) + L" ") != std::wstring::npos);
    BOOST_CHECK(call.Message.find(L" childClass=x86 childStatus=succeeded ") != std::wstring::npos);
    BOOST_CHECK(call.Message.find(
        L" payloadRole=x86 payloadPath=\"" + std::wstring(x86PayloadPath.cbegin(), x86PayloadPath.cend()) + L"\"") != std::wstring::npos);
    BOOST_CHECK(call.Message.find(L" route=local stage=injection error=193") != std::wstring::npos);
    DetouredProcessInjectorTestStubs::ResetDiagnosticCall();
}

BOOST_AUTO_TEST_SUITE_END()
