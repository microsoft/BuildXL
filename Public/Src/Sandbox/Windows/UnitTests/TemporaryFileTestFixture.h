// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <Windows.h>

#include <boost/test/unit_test.hpp>
#include <string>

namespace DetoursTestUtilities
{
    /// Owns a temporary file path for native payload/image tests and attempts cleanup at scope exit.
    class TemporaryFile
    {
    public:
        /// Creates the temporary file; required Windows API failures fail the native test immediately.
        TemporaryFile()
        {
            wchar_t temporaryDirectory[MAX_PATH] = {};
            const DWORD directoryLength = GetTempPathW(
                static_cast<DWORD>(_countof(temporaryDirectory)),
                temporaryDirectory);
            BOOST_REQUIRE(directoryLength != 0);
            BOOST_REQUIRE(directoryLength < _countof(temporaryDirectory));

            wchar_t path[MAX_PATH] = {};
            BOOST_REQUIRE(
                GetTempFileNameW(
                    temporaryDirectory,
                    L"bxl",
                    0,
                    path) != 0);
            m_path = path;
        }

        ~TemporaryFile()
        {
            if (!m_path.empty())
            {
                DeleteFileW(m_path.c_str());
            }
        }

        const std::wstring& Path() const noexcept
        {
            return m_path;
        }

        /// Deletes the file while retaining its path for missing-path tests; fails the test if deletion fails.
        void Delete()
        {
            BOOST_REQUIRE(DeleteFileW(m_path.c_str()) != FALSE);
        }

        TemporaryFile(const TemporaryFile&) = delete;
        TemporaryFile& operator=(const TemporaryFile&) = delete;
        TemporaryFile(TemporaryFile&&) = delete;
        TemporaryFile& operator=(TemporaryFile&&) = delete;

    private:
        std::wstring m_path;
    };
}
