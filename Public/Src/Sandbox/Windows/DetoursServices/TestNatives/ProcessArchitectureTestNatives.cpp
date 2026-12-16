// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"
#include "ProcessArchitectureDetector.h"
#include "ProcessArchitectureTestFixture.h"
#include "ProcessImageReader.h"

#include <utility>

// Compiles the production detector with a thread-local query seam for native evidence and injection-failure tests.

namespace
{
    thread_local DetoursTestUtilities::ProcessMachineQueryOverride s_machineQuery = {};
    thread_local unsigned s_currentProcessMachineQueries = 0;

    DWORD GetProcessIdPreservingLastError(HANDLE process) noexcept
    {
        const DWORD error = GetLastError();
        const DWORD processId = GetProcessId(process);
        SetLastError(error);
        return processId;
    }

    _Success_(return != FALSE)
    BOOL WINAPI QueryProcessInformationForTest(
        HANDLE process, PROCESS_INFORMATION_CLASS infoClass, _Out_writes_bytes_(size) LPVOID information, DWORD size) noexcept
    {
        if (infoClass == ProcessMachineTypeInfo && GetProcessIdPreservingLastError(process) == GetCurrentProcessId())
        {
            ++s_currentProcessMachineQueries;
        }

        if (s_machineQuery.ProcessId != 0 && infoClass == ProcessMachineTypeInfo
            && size == sizeof(PROCESS_MACHINE_INFORMATION))
        {
            if (GetProcessIdPreservingLastError(process) == s_machineQuery.ProcessId)
            {
                if (s_machineQuery.Error != ERROR_SUCCESS)
                {
                    SetLastError(s_machineQuery.Error);
                    return FALSE;
                }

                auto& machine = *static_cast<PROCESS_MACHINE_INFORMATION*>(information);
                machine = {};
                machine.ProcessMachine = s_machineQuery.Machine;
                return TRUE;
            }
        }

        return GetProcessInformation(process, infoClass, information, size);
    }
}

void DetoursTestUtilities::SwapProcessMachineQueryForTesting(ProcessMachineQueryOverride& query) noexcept
{
    std::swap(s_machineQuery, query);
}

unsigned DetoursTestUtilities::GetCurrentProcessMachineQueryCountForTesting() noexcept
{
    return s_currentProcessMachineQueries;
}

// Keep the Win32 declarations intact and substitute the query only in this test translation unit.
#define GetProcessInformation QueryProcessInformationForTest
#include "ProcessArchitectureDetector.cpp"
#undef GetProcessInformation
