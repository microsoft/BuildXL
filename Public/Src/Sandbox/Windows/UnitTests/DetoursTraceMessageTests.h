// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <Detours.BuildXL.TraceMessage.h>

#include <string>

BOOST_AUTO_TEST_SUITE(DetoursTraceMessageTests)

namespace
{
    struct TraceCall
    {
        BOOLEAN ProviderIsEnabled = TRUE;
        REGHANDLE EnabledHandle = 0;
        UCHAR EnabledLevel = 0;
        ULONGLONG EnabledKeywords = 0;
        unsigned EnabledCalls = 0;
        REGHANDLE WriteHandle = 0;
        UCHAR WriteLevel = 0;
        ULONGLONG WriteKeyword = 0;
        std::wstring Message;
        unsigned WriteCalls = 0;
    };

    TraceCall s_traceCall;

    BOOLEAN WINAPI ProviderEnabled(
        REGHANDLE handle,
        UCHAR level,
        ULONGLONG keywords)
    {
        s_traceCall.EnabledHandle = handle;
        s_traceCall.EnabledLevel = level;
        s_traceCall.EnabledKeywords = keywords;
        ++s_traceCall.EnabledCalls;
        SetLastError(ERROR_INVALID_HANDLE);
        return s_traceCall.ProviderIsEnabled;
    }

    ULONG WINAPI WriteString(
        REGHANDLE handle,
        UCHAR level,
        ULONGLONG keyword,
        PCWSTR message)
    {
        s_traceCall.WriteHandle = handle;
        s_traceCall.WriteLevel = level;
        s_traceCall.WriteKeyword = keyword;
        s_traceCall.Message = message != nullptr ? message : L"";
        ++s_traceCall.WriteCalls;
        SetLastError(ERROR_INVALID_DATA);
        return ERROR_ACCESS_DENIED;
    }
}

BOOST_AUTO_TEST_CASE(ForwardsCompleteMessageAndPreservesLastError)
{
    s_traceCall = {};
    constexpr REGHANDLE traceHandle = 7;
    constexpr UCHAR level = 4;
    const std::wstring message(1024, L'x');

    SetLastError(ERROR_RETRY);
    const ULONG result = BuildXLDetoursTracing::WriteMessage(
        traceHandle,
        level,
        message.c_str(),
        ProviderEnabled,
        WriteString);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_ACCESS_DENIED);
    BOOST_CHECK_EQUAL(lastError, ERROR_RETRY);
    BOOST_REQUIRE_EQUAL(s_traceCall.EnabledCalls, 1U);
    BOOST_CHECK_EQUAL(s_traceCall.EnabledHandle, traceHandle);
    BOOST_CHECK_EQUAL(s_traceCall.EnabledLevel, level);
    BOOST_CHECK_EQUAL(s_traceCall.EnabledKeywords, ~0ULL);
    BOOST_REQUIRE_EQUAL(s_traceCall.WriteCalls, 1U);
    BOOST_CHECK_EQUAL(s_traceCall.WriteHandle, traceHandle);
    BOOST_CHECK_EQUAL(s_traceCall.WriteLevel, level);
    BOOST_CHECK_EQUAL(s_traceCall.WriteKeyword, 0ULL);
    BOOST_CHECK(s_traceCall.Message == message);
}

BOOST_AUTO_TEST_CASE(DoesNotWriteWhenProviderIsDisabled)
{
    s_traceCall = {};
    s_traceCall.ProviderIsEnabled = FALSE;
    constexpr REGHANDLE traceHandle = 7;
    constexpr UCHAR level = 4;

    SetLastError(ERROR_RETRY);
    const ULONG result = BuildXLDetoursTracing::WriteMessage(
        traceHandle,
        level,
        L"disabled message",
        ProviderEnabled,
        WriteString);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_SUCCESS);
    BOOST_CHECK_EQUAL(lastError, ERROR_RETRY);
    BOOST_REQUIRE_EQUAL(s_traceCall.EnabledCalls, 1U);
    BOOST_CHECK_EQUAL(s_traceCall.EnabledHandle, traceHandle);
    BOOST_CHECK_EQUAL(s_traceCall.EnabledLevel, level);
    BOOST_CHECK_EQUAL(s_traceCall.EnabledKeywords, ~0ULL);
    BOOST_CHECK_EQUAL(s_traceCall.WriteCalls, 0U);
}

BOOST_AUTO_TEST_CASE(FormatsOnlyEnabledMessagesAndReturnsWriteStatus)
{
    const std::wstring message(1024, L'x');
    for (bool enabled : { false, true })
    {
        BOOST_TEST_CONTEXT("enabled " << enabled)
        {
            s_traceCall = {};
            s_traceCall.ProviderIsEnabled = enabled ? TRUE : FALSE;
            unsigned formatCalls = 0;

            SetLastError(ERROR_RETRY);
            const ULONG result = BuildXLDetoursTracing::WriteFormattedMessage(
                4,
                [](UCHAR level) { return BuildXLDetoursTracing::IsEnabled(7, level, ProviderEnabled); },
                [&]()
                {
                    ++formatCalls;
                    SetLastError(ERROR_INVALID_PARAMETER);
                    return message;
                },
                [](UCHAR level, PCWSTR text)
                {
                    return BuildXLDetoursTracing::WriteMessage(7, level, text, ProviderEnabled, WriteString);
                });
            const DWORD lastError = GetLastError();

            BOOST_CHECK_EQUAL(formatCalls, enabled ? 1U : 0U);
            BOOST_CHECK_EQUAL(s_traceCall.EnabledCalls, enabled ? 2U : 1U);
            BOOST_CHECK_EQUAL(s_traceCall.WriteCalls, enabled ? 1U : 0U);
            BOOST_CHECK_EQUAL(result, enabled ? ERROR_ACCESS_DENIED : ERROR_SUCCESS);
            BOOST_CHECK_EQUAL(lastError, ERROR_RETRY);
            BOOST_CHECK(s_traceCall.Message == (enabled ? message : L""));
        }
    }
}

BOOST_AUTO_TEST_CASE(DoesNotQueryOrWriteWithZeroHandle)
{
    s_traceCall = {};

    SetLastError(ERROR_RETRY);
    const ULONG result = BuildXLDetoursTracing::WriteMessage(
        0,
        4,
        L"unregistered message",
        ProviderEnabled,
        WriteString);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_SUCCESS);
    BOOST_CHECK_EQUAL(lastError, ERROR_RETRY);
    BOOST_CHECK_EQUAL(s_traceCall.EnabledCalls, 0U);
    BOOST_CHECK_EQUAL(s_traceCall.WriteCalls, 0U);
}

BOOST_AUTO_TEST_CASE(PreservesLastErrorAtDirectEnabledQuery)
{
    struct EnabledQueryCase
    {
        REGHANDLE Handle;
        BOOLEAN ProviderIsEnabled;
        BOOL ExpectedEnabled;
        unsigned ExpectedQueries;
    };

    constexpr EnabledQueryCase cases[] = {
        { 0, TRUE, FALSE, 0U },
        { 7, FALSE, FALSE, 1U },
        { 7, TRUE, TRUE, 1U },
    };
    constexpr UCHAR level = 4;

    for (const auto& queryCase : cases)
    {
        BOOST_TEST_CONTEXT("handle " << queryCase.Handle
            << ", provider enabled " << (queryCase.ProviderIsEnabled != FALSE))
        {
            s_traceCall = {};
            s_traceCall.ProviderIsEnabled = queryCase.ProviderIsEnabled;

            SetLastError(ERROR_RETRY);
            const BOOL enabled = BuildXLDetoursTracing::IsEnabled(
                queryCase.Handle,
                level,
                ProviderEnabled);
            const DWORD lastError = GetLastError();

            BOOST_CHECK_EQUAL(enabled, queryCase.ExpectedEnabled);
            BOOST_CHECK_EQUAL(lastError, ERROR_RETRY);
            BOOST_REQUIRE_EQUAL(s_traceCall.EnabledCalls, queryCase.ExpectedQueries);
            if (queryCase.ExpectedQueries != 0)
            {
                BOOST_CHECK_EQUAL(s_traceCall.EnabledHandle, queryCase.Handle);
                BOOST_CHECK_EQUAL(s_traceCall.EnabledLevel, level);
                BOOST_CHECK_EQUAL(s_traceCall.EnabledKeywords, ~0ULL);
            }

            BOOST_CHECK_EQUAL(s_traceCall.WriteCalls, 0U);
        }
    }
}

BOOST_AUTO_TEST_SUITE_END()
