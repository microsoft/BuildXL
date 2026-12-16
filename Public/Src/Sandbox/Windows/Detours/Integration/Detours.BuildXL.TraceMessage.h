// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <Windows.h>
#include <Evntprov.h>

#include <new>
#include <stdexcept>
#include <string>

namespace BuildXLDetoursTracing
{
    // Last-error-preserving ETW message helpers shared by the integration adapter, legacy fork tracing, diagnostics and native tests.
    using ProviderEnabledFunction = decltype(EventProviderEnabled);
    using WriteStringFunction = decltype(EventWriteString);

    /// Formats only when enabled; maps allocation/length/conversion exceptions to Win32 errors and preserves GetLastError.
    template <typename Enabled, typename Format, typename Write>
    inline ULONG WriteFormattedMessage(UCHAR level, const Enabled& enabled, const Format& format, const Write& write)
    {
        const DWORD error = GetLastError();
        ULONG result = ERROR_SUCCESS;
        if (enabled(level))
        {
            try
            {
                const std::wstring message = format();
                result = write(level, message.c_str());
            }
            catch (const std::bad_alloc&)
            {
                result = ERROR_NOT_ENOUGH_MEMORY;
            }
            catch (const std::length_error&)
            {
                result = ERROR_ARITHMETIC_OVERFLOW;
            }
            catch (const std::range_error&)
            {
                result = ERROR_NO_UNICODE_TRANSLATION;
            }
        }

        SetLastError(error);
        return result;
    }

    /// Queries the requested level for a nonzero handle; a missing handle returns false without changing GetLastError.
    inline BOOL IsEnabled(
        REGHANDLE traceHandle,
        UCHAR level,
        ProviderEnabledFunction& providerEnabled)
    {
        const DWORD error = GetLastError();
        const BOOL enabled = traceHandle != 0
            && providerEnabled(traceHandle, level, ~0ULL);
        SetLastError(error);
        return enabled;
    }

    /// Writes only when enabled; otherwise returns ERROR_SUCCESS, preserving GetLastError in either case.
    inline ULONG WriteMessage(
        REGHANDLE traceHandle,
        UCHAR level,
        PCWSTR message,
        ProviderEnabledFunction& providerEnabled,
        WriteStringFunction& writeString)
    {
        const DWORD error = GetLastError();
        ULONG result = ERROR_SUCCESS;
        if (IsEnabled(traceHandle, level, providerEnabled))
        {
            result = writeString(traceHandle, level, 0, message);
        }

        SetLastError(error);
        return result;
    }
}
