// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <ProcessInjectionPlanner.h>

BOOST_AUTO_TEST_SUITE(ProcessInjectionPlannerTests)

namespace
{
    ProcessPayloadAvailability AllPayloads()
    {
        ProcessPayloadAvailability payloads = {};
        payloads.X86 = true;
        payloads.X64 = true;
        payloads.Arm64 = true;
        return payloads;
    }

    ProcessInjectionCapabilities DefaultCapabilities(
        ProcessArchitecture injectorArchitecture)
    {
        ProcessInjectionCapabilities capabilities = {};
        capabilities.InjectorArchitecture = injectorArchitecture;
        capabilities.Payloads = AllPayloads();
        capabilities.CanApplyMappingLocally = true;
        capabilities.CanUseRemoteInjector = true;
        return capabilities;
    }

    void VerifyPlan(
        const ProcessInjectionCapabilities& capabilities,
        ProcessArchitecture targetArchitecture,
        ProcessInjectionRoute expectedRoute,
        DWORD expectedError)
    {
        const ProcessInjectionPlan plan =
            PlanProcessInjection(capabilities, targetArchitecture);

        BOOST_CHECK(plan.Route == expectedRoute);
        BOOST_CHECK(
            plan.RequiredPayload
            == (targetArchitecture == ProcessArchitecture::Arm64Ec
                ? ProcessArchitecture::X64
                : targetArchitecture));
        BOOST_CHECK_EQUAL(plan.Error, expectedError);
    }
}

BOOST_AUTO_TEST_CASE(EncodesInitialCapabilityTable)
{
    struct TestCase
    {
        ProcessArchitecture InjectorArchitecture;
        ProcessArchitecture TargetArchitecture;
        ProcessInjectionRoute ExpectedRoute;
    };

    const TestCase testCases[] = {
        {ProcessArchitecture::X64, ProcessArchitecture::X86, ProcessInjectionRoute::Local},
        {ProcessArchitecture::X64, ProcessArchitecture::X64, ProcessInjectionRoute::Local},
        {ProcessArchitecture::X64, ProcessArchitecture::Arm64, ProcessInjectionRoute::Local},
        {ProcessArchitecture::X64, ProcessArchitecture::Arm64Ec, ProcessInjectionRoute::Local},
        {ProcessArchitecture::Arm64Ec, ProcessArchitecture::X86, ProcessInjectionRoute::Local},
        {ProcessArchitecture::Arm64Ec, ProcessArchitecture::X64, ProcessInjectionRoute::Local},
        {ProcessArchitecture::Arm64Ec, ProcessArchitecture::Arm64, ProcessInjectionRoute::Local},
        {ProcessArchitecture::Arm64Ec, ProcessArchitecture::Arm64Ec, ProcessInjectionRoute::Local},
        {ProcessArchitecture::X86, ProcessArchitecture::X86, ProcessInjectionRoute::Local},
        {ProcessArchitecture::X86, ProcessArchitecture::X64, ProcessInjectionRoute::Remote},
        {ProcessArchitecture::X86, ProcessArchitecture::Arm64, ProcessInjectionRoute::Remote},
        {ProcessArchitecture::X86, ProcessArchitecture::Arm64Ec, ProcessInjectionRoute::Remote},
        {ProcessArchitecture::Arm64, ProcessArchitecture::Arm64, ProcessInjectionRoute::Local},
        {ProcessArchitecture::Arm64, ProcessArchitecture::X86, ProcessInjectionRoute::Remote},
        {ProcessArchitecture::Arm64, ProcessArchitecture::X64, ProcessInjectionRoute::Remote},
        {ProcessArchitecture::Arm64, ProcessArchitecture::Arm64Ec, ProcessInjectionRoute::Remote},
    };

    for (const TestCase& testCase : testCases)
    {
        VerifyPlan(
            DefaultCapabilities(testCase.InjectorArchitecture),
            testCase.TargetArchitecture,
            testCase.ExpectedRoute,
            ERROR_SUCCESS);
    }
}

BOOST_AUTO_TEST_CASE(UsesX64PayloadForArm64EcTarget)
{
    ProcessInjectionCapabilities capabilities =
        DefaultCapabilities(ProcessArchitecture::X64);
    capabilities.Payloads.X64 = false;

    ProcessInjectionPlan plan =
        PlanProcessInjection(capabilities, ProcessArchitecture::Arm64Ec);
    BOOST_CHECK(plan.Route == ProcessInjectionRoute::Rejected);
    BOOST_CHECK(plan.RequiredPayload == ProcessArchitecture::X64);
    BOOST_CHECK_EQUAL(plan.Error, ERROR_MOD_NOT_FOUND);

    capabilities.Payloads.X64 = true;
    plan = PlanProcessInjection(
        capabilities,
        ProcessArchitecture::Arm64Ec);
    BOOST_CHECK(plan.Route == ProcessInjectionRoute::Local);
    BOOST_CHECK(plan.RequiredPayload == ProcessArchitecture::X64);
    BOOST_CHECK_EQUAL(plan.Error, ERROR_SUCCESS);
}

BOOST_AUTO_TEST_CASE(PreservesForcedAndMappingBrokerRoutes)
{
    ProcessInjectionCapabilities x86Capabilities =
        DefaultCapabilities(ProcessArchitecture::X86);
    x86Capabilities.ForceRemoteInjection = true;
    VerifyPlan(
        x86Capabilities,
        ProcessArchitecture::X86,
        ProcessInjectionRoute::Remote,
        ERROR_SUCCESS);

    x86Capabilities.ForceRemoteInjection = false;
    x86Capabilities.HasMappingHandle = true;
    x86Capabilities.CanApplyMappingLocally = false;
    VerifyPlan(
        x86Capabilities,
        ProcessArchitecture::X86,
        ProcessInjectionRoute::Remote,
        ERROR_SUCCESS);

    ProcessInjectionCapabilities arm64Capabilities =
        DefaultCapabilities(ProcessArchitecture::Arm64);
    arm64Capabilities.HasMappingHandle = true;
    arm64Capabilities.CanApplyMappingLocally = false;
    VerifyPlan(
        arm64Capabilities,
        ProcessArchitecture::Arm64,
        ProcessInjectionRoute::Remote,
        ERROR_SUCCESS);

    ProcessInjectionCapabilities x64Capabilities =
        DefaultCapabilities(ProcessArchitecture::X64);
    x64Capabilities.HasMappingHandle = true;
    VerifyPlan(
        x64Capabilities,
        ProcessArchitecture::Arm64,
        ProcessInjectionRoute::Local,
        ERROR_SUCCESS);
}

BOOST_AUTO_TEST_CASE(RejectsMissingPayloads)
{
    const ProcessArchitecture architectures[] = {
        ProcessArchitecture::X86,
        ProcessArchitecture::X64,
        ProcessArchitecture::Arm64,
        ProcessArchitecture::Arm64Ec,
    };

    for (ProcessArchitecture architecture : architectures)
    {
        ProcessInjectionCapabilities capabilities =
            DefaultCapabilities(ProcessArchitecture::X64);

        switch (architecture)
        {
        case ProcessArchitecture::X86:
            capabilities.Payloads.X86 = false;
            break;
        case ProcessArchitecture::X64:
            capabilities.Payloads.X64 = false;
            break;
        case ProcessArchitecture::Arm64:
            capabilities.Payloads.Arm64 = false;
            break;
        case ProcessArchitecture::Arm64Ec:
            capabilities.Payloads.X64 = false;
            break;
        case ProcessArchitecture::Unsupported:
            BOOST_FAIL("Unexpected architecture");
            break;
        }

        VerifyPlan(
            capabilities,
            architecture,
            ProcessInjectionRoute::Rejected,
            ERROR_MOD_NOT_FOUND);
    }
}

BOOST_AUTO_TEST_CASE(RejectsUnavailableBroker)
{
    ProcessInjectionCapabilities capabilities =
        DefaultCapabilities(ProcessArchitecture::X86);
    capabilities.CanUseRemoteInjector = false;

    VerifyPlan(
        capabilities,
        ProcessArchitecture::X64,
        ProcessInjectionRoute::Rejected,
        ERROR_INVALID_FUNCTION);
}

BOOST_AUTO_TEST_CASE(RejectsUnsupportedArchitectures)
{
    VerifyPlan(
        DefaultCapabilities(ProcessArchitecture::Unsupported),
        ProcessArchitecture::X64,
        ProcessInjectionRoute::Rejected,
        ERROR_NOT_SUPPORTED);

    VerifyPlan(
        DefaultCapabilities(ProcessArchitecture::X64),
        ProcessArchitecture::Unsupported,
        ProcessInjectionRoute::Rejected,
        ERROR_NOT_SUPPORTED);
}

BOOST_AUTO_TEST_SUITE_END()
