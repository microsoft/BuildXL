// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include "targetver.h"
#include <Windows.h>
#include "DetoursTestApi.h"

namespace DetoursTestUtilities
{
    /// Thread-local process-machine query replacement used by native classification and injection-failure tests.
    struct ProcessMachineQueryOverride
    {
        DWORD ProcessId;
        USHORT Machine;
        DWORD Error;
    };

    /// Exchanges the current thread's override with query so nested test scopes can restore their predecessor.
    BUILDXL_DETOURS_TEST_API void SwapProcessMachineQueryForTesting(ProcessMachineQueryOverride& query) noexcept;

    // Counts this thread's ProcessMachineTypeInfo queries against the current process.
    BUILDXL_DETOURS_TEST_API unsigned GetCurrentProcessMachineQueryCountForTesting() noexcept;

    /// Installs a test process-machine response for this thread and restores the previous response at scope exit.
    class ScopedProcessMachineQuery
    {
    public:
        /// Makes the current process report AMD64 machine evidence to the test classifier.
        ScopedProcessMachineQuery() noexcept
            : ScopedProcessMachineQuery(GetCurrentProcessId(), IMAGE_FILE_MACHINE_AMD64)
        {
        }

        /// Overrides machine evidence or query failure for processId; unrelated queries still use the OS.
        ScopedProcessMachineQuery(DWORD processId, USHORT machine, DWORD error = ERROR_SUCCESS) noexcept
            : m_previous{processId, machine, error}
        {
            SwapProcessMachineQueryForTesting(m_previous);
        }

        ~ScopedProcessMachineQuery()
        {
            SwapProcessMachineQueryForTesting(m_previous);
        }

        ScopedProcessMachineQuery(const ScopedProcessMachineQuery&) = delete;
        ScopedProcessMachineQuery& operator=(const ScopedProcessMachineQuery&) = delete;
        ScopedProcessMachineQuery(ScopedProcessMachineQuery&&) = delete;
        ScopedProcessMachineQuery& operator=(ScopedProcessMachineQuery&&) = delete;

    private:
        ProcessMachineQueryOverride m_previous;
    };
}
