// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <ProcessArchitectureDetector.h>

#include "TestNatives/ProcessArchitectureTestFixture.h"
#include "SuspendedProcessTestFixture.h"

#include <string>
#include <vector>

BOOST_AUTO_TEST_SUITE(ProcessArchitectureDetectorTests)

namespace
{
    USHORT GetExpectedCurrentProcessNativeMachine()
    {
        typedef BOOL(WINAPI* IsWow64Process2Function)(
            HANDLE processHandle,
            USHORT* processMachine,
            USHORT* nativeMachine);

        HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
        if (kernel32 == nullptr)
        {
            return IMAGE_FILE_MACHINE_UNKNOWN;
        }

#pragma warning(push)
#pragma warning(disable: 4191 26490)
        const IsWow64Process2Function isWow64Process2 =
            reinterpret_cast<IsWow64Process2Function>(
                GetProcAddress(kernel32, "IsWow64Process2"));
#pragma warning(pop)

        if (isWow64Process2 == nullptr)
        {
            return IMAGE_FILE_MACHINE_UNKNOWN;
        }

        USHORT processMachine = IMAGE_FILE_MACHINE_UNKNOWN;
        USHORT nativeMachine = IMAGE_FILE_MACHINE_UNKNOWN;
        if (!isWow64Process2(
                GetCurrentProcess(),
                &processMachine,
                &nativeMachine))
        {
            return IMAGE_FILE_MACHINE_UNKNOWN;
        }

        return nativeMachine;
    }

    void VerifyClassification(
        const ProcessArchitectureResult& result, ProcessArchitecture expectedArchitecture, USHORT expectedMachine)
    {
        BOOST_REQUIRE_MESSAGE(
            result.Status == ProcessArchitectureDetectionStatus::Succeeded,
            "Process architecture detection failed with status " << static_cast<unsigned>(result.Status)
                << " (Win32 error " << result.Error << ")");
        BOOST_REQUIRE_EQUAL(result.Error, ERROR_SUCCESS);
        BOOST_CHECK(result.Architecture == expectedArchitecture);
        BOOST_CHECK(result.ImageBase != nullptr);
        BOOST_CHECK_EQUAL(result.Evidence.ProcessMachine, expectedMachine);
        BOOST_CHECK_EQUAL(result.Evidence.ImageMachine, expectedMachine);
    }

    void VerifySuspendedProcessArchitecture(
        const std::wstring& applicationPath,
        ProcessArchitecture expectedArchitecture,
        USHORT expectedMachine)
    {
        DetoursTestUtilities::SuspendedProcess process(applicationPath);
        BOOST_REQUIRE_MESSAGE(
            process.WasCreated(),
            "CreateProcessW failed with error " << GetLastError());

        PROCESS_MACHINE_INFORMATION machine = {};
        const BOOL queried = GetProcessInformation(
            process.ProcessHandle(), ProcessMachineTypeInfo, &machine, sizeof(machine));
        const DWORD error = queried != FALSE ? ERROR_SUCCESS : GetLastError();
        const ProcessArchitectureResult result = GetProcessArchitecture(process.ProcessHandle());

        if (queried != FALSE)
        {
            BOOST_CHECK_EQUAL(result.Evidence.MachineAttributes, static_cast<DWORD>(machine.MachineAttributes));
            VerifyClassification(result, expectedArchitecture, expectedMachine);
        }
        else
        {
            BOOST_CHECK_MESSAGE(
                error == ERROR_INVALID_PARAMETER || error == ERROR_NOT_SUPPORTED || error == ERROR_CALL_NOT_IMPLEMENTED,
                "Unexpected machine type query error " << error);
            BOOST_CHECK(result.Status == ProcessArchitectureDetectionStatus::ProcessMachineQueryFailed);
            BOOST_CHECK(result.Architecture == ProcessArchitecture::Unsupported);
            BOOST_CHECK(result.ImageBase == nullptr);
            BOOST_CHECK_EQUAL(result.Error, error);
        }

        const DetoursTestUtilities::ScopedProcessMachineQuery query(process.ProcessId(), expectedMachine);
        VerifyClassification(GetProcessArchitecture(process.ProcessHandle()), expectedArchitecture, expectedMachine);
    }
}

BOOST_AUTO_TEST_CASE(CollectsCurrentProcessMachineCapabilities)
{
    PROCESS_MACHINE_INFORMATION processMachineInformation = {};
    const bool supportsProcessMachineTypeInfo = GetProcessInformation(
        GetCurrentProcess(),
        ProcessMachineTypeInfo,
        &processMachineInformation,
        sizeof(processMachineInformation)) != FALSE;

    const ProcessMachineCapabilities capabilities =
        GetCurrentProcessMachineCapabilities();

    BOOST_CHECK_EQUAL(
        capabilities.NativeMachine,
        GetExpectedCurrentProcessNativeMachine());
    BOOST_CHECK_EQUAL(
        capabilities.SupportsProcessMachineTypeInfo,
        supportsProcessMachineTypeInfo);
}

BOOST_AUTO_TEST_CASE(FailsClosedForInvalidProcessHandle)
{
    const ProcessArchitectureResult result = GetProcessArchitecture(nullptr);

    BOOST_CHECK(
        result.Status
        == ProcessArchitectureDetectionStatus::ProcessMachineQueryFailed);
    BOOST_CHECK(result.Architecture == ProcessArchitecture::Unsupported);
    BOOST_CHECK(result.ImageBase == nullptr);
    BOOST_CHECK(result.Error != ERROR_SUCCESS);
}

BOOST_AUTO_TEST_CASE(ReportsUnavailableMachineQueryOnValidProcess)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery query(
        GetCurrentProcessId(), IMAGE_FILE_MACHINE_UNKNOWN, ERROR_INVALID_PARAMETER);

    const ProcessArchitectureResult result = GetProcessArchitecture(GetCurrentProcess());
    BOOST_CHECK(result.Status == ProcessArchitectureDetectionStatus::ProcessMachineQueryFailed);
    BOOST_CHECK(result.Architecture == ProcessArchitecture::Unsupported);
    BOOST_CHECK(result.ImageBase == nullptr);
    BOOST_CHECK_EQUAL(result.Error, ERROR_INVALID_PARAMETER);
}

BOOST_AUTO_TEST_CASE(ReportsMainImageQueryFailureSeparately)
{
    const DetoursTestUtilities::ScopedProcessMachineQuery query;
    HANDLE processHandle = OpenProcess(
        PROCESS_QUERY_LIMITED_INFORMATION,
        FALSE,
        GetCurrentProcessId());
    BOOST_REQUIRE(processHandle != nullptr);

    const ProcessArchitectureResult result =
        GetProcessArchitecture(processHandle);
    CloseHandle(processHandle);

    BOOST_CHECK_MESSAGE(
        result.Status == ProcessArchitectureDetectionStatus::MainImageQueryFailed,
        "Expected an image query failure, got status " << static_cast<unsigned>(result.Status)
            << " (Win32 error " << result.Error << ")");
    BOOST_CHECK(result.Architecture == ProcessArchitecture::Unsupported);
    BOOST_CHECK(result.ImageBase == nullptr);
    BOOST_CHECK(result.Error != ERROR_SUCCESS);
}

BOOST_AUTO_TEST_CASE(ClassifiesSuspendedX64Process)
{
    VerifySuspendedProcessArchitecture(
        DetoursTestUtilities::GetCurrentExecutablePath(),
        ProcessArchitecture::X64,
        IMAGE_FILE_MACHINE_AMD64);
}

BOOST_AUTO_TEST_CASE(ClassifiesSuspendedX86Process)
{
    VerifySuspendedProcessArchitecture(
        DetoursTestUtilities::GetX86CommandPromptPath(),
        ProcessArchitecture::X86,
        IMAGE_FILE_MACHINE_I386);
}

BOOST_AUTO_TEST_SUITE_END()
