// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <Windows.h>

#include <boost/test/unit_test.hpp>
#include <string>
#include <vector>

namespace DetoursTestUtilities
{
    /// Owns an unstarted child for native image/classification tests; cleanup attempts termination and closes the process/thread handles.
    class SuspendedProcess
    {
    public:
        /// Attempts CREATE_SUSPENDED without inherited handles; WasCreated lets tests check creation before using the process.
        explicit SuspendedProcess(const std::wstring& applicationPath)
        {
            STARTUPINFOW startupInformation = {};
            startupInformation.cb = sizeof(startupInformation);

            m_created = CreateProcessW(
                applicationPath.c_str(),
                nullptr,
                nullptr,
                nullptr,
                FALSE,
                CREATE_NO_WINDOW | CREATE_SUSPENDED,
                nullptr,
                nullptr,
                &startupInformation,
                &m_processInformation) != FALSE;
        }

        ~SuspendedProcess()
        {
            if (m_processInformation.hProcess != nullptr)
            {
                TerminateProcess(m_processInformation.hProcess, ERROR_PROCESS_ABORTED);
                WaitForSingleObject(m_processInformation.hProcess, 5000);
                CloseHandle(m_processInformation.hProcess);
            }

            if (m_processInformation.hThread != nullptr)
            {
                CloseHandle(m_processInformation.hThread);
            }
        }

        bool WasCreated() const
        {
            return m_created;
        }

        HANDLE ProcessHandle() const
        {
            return m_processInformation.hProcess;
        }

        DWORD ProcessId() const
        {
            return m_processInformation.dwProcessId;
        }

        SuspendedProcess(const SuspendedProcess&) = delete;
        SuspendedProcess& operator=(const SuspendedProcess&) = delete;

    private:
        PROCESS_INFORMATION m_processInformation = {};
        bool m_created = false;
    };

    /// Resolves the native test executable path, failing the test if Windows cannot provide an untruncated path.
    inline std::wstring GetCurrentExecutablePath()
    {
        std::vector<wchar_t> path(32768);
        const DWORD length = GetModuleFileNameW(
            nullptr,
            path.data(),
            static_cast<DWORD>(path.size()));

        BOOST_REQUIRE(length != 0);
        BOOST_REQUIRE(length < path.size());
        return std::wstring(path.data(), length);
    }

    /// Resolves the Windows SysWOW64 command prompt used as the x86 classification fixture.
    inline std::wstring GetX86CommandPromptPath()
    {
        std::vector<wchar_t> windowsDirectory(32768);
        const UINT length = GetWindowsDirectoryW(
            windowsDirectory.data(),
            static_cast<UINT>(windowsDirectory.size()));

        BOOST_REQUIRE(length != 0);
        BOOST_REQUIRE(length < windowsDirectory.size());
        return std::wstring(windowsDirectory.data(), length)
            + L"\\SysWOW64\\cmd.exe";
    }
}
