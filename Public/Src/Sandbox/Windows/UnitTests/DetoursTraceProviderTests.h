// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <Detours.BuildXL.TraceProvider.h>

#include <string>

BOOST_AUTO_TEST_SUITE(DetoursTraceProviderTests)

namespace
{
    constexpr REGHANDLE RegisteredHandle = 67;
    constexpr REGHANDLE BorrowedHandle = 89;

    struct ProviderCall
    {
        ULONG RegisterResult = ERROR_SUCCESS;
        ULONG UnregisterResult = ERROR_SUCCESS;
        unsigned RegisterCalls = 0;
        unsigned UnregisterCalls = 0;
        GUID Provider = {};
        PENABLECALLBACK Callback = nullptr;
        PVOID Context = nullptr;
        REGHANDLE UnregisteredHandle = 0;
        std::atomic<REGHANDLE>* ActiveHandleForObservation = nullptr;
        REGHANDLE HandleDuringRegistration = 0;
        bool RegistersIntoActiveHandle = false;
        std::string Sequence;
    };

    ProviderCall s_providerCall;

    ULONG WINAPI RegisterProvider(
        LPCGUID provider,
        PENABLECALLBACK callback,
        PVOID context,
        PREGHANDLE handle)
    {
        ++s_providerCall.RegisterCalls;
        s_providerCall.Provider = *provider;
        s_providerCall.Callback = callback;
        s_providerCall.Context = context;
        s_providerCall.Sequence.append("R");
        *handle = s_providerCall.RegisterResult == ERROR_SUCCESS ? RegisteredHandle : 0;
        if (s_providerCall.ActiveHandleForObservation != nullptr)
        {
            const void* registrationStorage = handle;
            const void* activeStorage = s_providerCall.ActiveHandleForObservation;
            s_providerCall.RegistersIntoActiveHandle =
                registrationStorage == activeStorage;
            s_providerCall.HandleDuringRegistration = s_providerCall.ActiveHandleForObservation->load();
        }
        SetLastError(ERROR_INVALID_HANDLE);
        return s_providerCall.RegisterResult;
    }

    ULONG WINAPI UnregisterProvider(REGHANDLE handle)
    {
        ++s_providerCall.UnregisterCalls;
        s_providerCall.UnregisteredHandle = handle;
        s_providerCall.Sequence.append("U");
        SetLastError(ERROR_INVALID_DATA);
        return s_providerCall.UnregisterResult;
    }
}

BOOST_AUTO_TEST_CASE(CachesRegistrationResultAndReleasesOnlyOwnedProvider)
{
    const GUID provider = {
        0x35192387, 0x1245, 0x4723,
        { 0x85, 0x20, 0x91, 0x44, 0x16, 0x72, 0x38, 0x50 }
    };

    struct ProviderState
    {
        REGHANDLE ExistingHandle;
        ULONG RegisterResult;
    };

    for (const ProviderState state : {
        ProviderState { 0, ERROR_SUCCESS },
        ProviderState { 0, ERROR_ACCESS_DENIED },
        ProviderState { BorrowedHandle, ERROR_ACCESS_DENIED },
    })
    {
        BOOST_TEST_CONTEXT("existing handle " << state.ExistingHandle
            << ", registration result " << state.RegisterResult)
        {
            s_providerCall = {};
            s_providerCall.RegisterResult = state.RegisterResult;
            const bool hasExistingProvider = state.ExistingHandle != 0;
            const bool ownsRegistration = !hasExistingProvider
                && state.RegisterResult == ERROR_SUCCESS;
            const ULONG expectedResult = hasExistingProvider
                ? ERROR_SUCCESS : state.RegisterResult;
            BuildXLDetoursTracing::ProviderRegistration registration = {};
            std::atomic<REGHANDLE> handle { state.ExistingHandle };

            SetLastError(ERROR_RETRY);
            const ULONG firstResult = BuildXLDetoursTracing::InitializeProvider(
                registration, handle, provider, RegisterProvider);
            const DWORD firstError = GetLastError();

            SetLastError(ERROR_TIMEOUT);
            const ULONG secondResult = BuildXLDetoursTracing::InitializeProvider(
                registration, handle, provider, RegisterProvider);
            const DWORD secondError = GetLastError();
            const REGHANDLE initializedHandle = handle.load();

            SetLastError(ERROR_ACCESS_DENIED);
            const ULONG releaseResult = BuildXLDetoursTracing::ReleaseProvider(
                registration, handle, UnregisterProvider);
            const DWORD releaseError = GetLastError();

            BOOST_CHECK_EQUAL(firstResult, expectedResult);
            BOOST_CHECK_EQUAL(secondResult, expectedResult);
            BOOST_CHECK_EQUAL(releaseResult, ERROR_SUCCESS);
            BOOST_CHECK_EQUAL(firstError, ERROR_RETRY);
            BOOST_CHECK_EQUAL(secondError, ERROR_TIMEOUT);
            BOOST_CHECK_EQUAL(releaseError, ERROR_ACCESS_DENIED);
            BOOST_CHECK_EQUAL(initializedHandle, hasExistingProvider
                ? BorrowedHandle : ownsRegistration ? RegisteredHandle : 0);
            BOOST_CHECK_EQUAL(handle.load(), hasExistingProvider ? BorrowedHandle : 0);
            BOOST_CHECK_EQUAL(s_providerCall.RegisterCalls, hasExistingProvider ? 0U : 1U);
            BOOST_CHECK_EQUAL(s_providerCall.UnregisterCalls, ownsRegistration ? 1U : 0U);
            BOOST_CHECK_EQUAL(s_providerCall.UnregisteredHandle, ownsRegistration ? RegisteredHandle : 0);
            BOOST_CHECK_EQUAL(s_providerCall.Sequence, hasExistingProvider
                ? "" : ownsRegistration ? "RU" : "R");
            BOOST_CHECK(s_providerCall.Callback == nullptr);
            BOOST_CHECK(s_providerCall.Context == nullptr);
            if (!hasExistingProvider)
            {
                BOOST_CHECK(IsEqualGUID(s_providerCall.Provider, provider));
            }
        }
    }
}

BOOST_AUTO_TEST_CASE(PropagatesUnregistrationFailure)
{
    s_providerCall = {};
    s_providerCall.UnregisterResult = ERROR_ACCESS_DENIED;
    BuildXLDetoursTracing::ProviderRegistration registration = {};
    std::atomic<REGHANDLE> handle { 0 };
    constexpr GUID provider = {};
    BOOST_REQUIRE_EQUAL(BuildXLDetoursTracing::InitializeProvider(
        registration, handle, provider, RegisterProvider), ERROR_SUCCESS);

    SetLastError(ERROR_TIMEOUT);
    const ULONG result = BuildXLDetoursTracing::ReleaseProvider(
        registration, handle, UnregisterProvider);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_ACCESS_DENIED);
    BOOST_CHECK_EQUAL(lastError, ERROR_TIMEOUT);
    BOOST_CHECK_EQUAL(handle.load(), RegisteredHandle);
    BOOST_CHECK_EQUAL(s_providerCall.RegisterCalls, 1U);
    BOOST_CHECK_EQUAL(s_providerCall.UnregisterCalls, 1U);
    BOOST_CHECK_EQUAL(s_providerCall.UnregisteredHandle, RegisteredHandle);
    BOOST_CHECK_EQUAL(s_providerCall.Sequence, "RU");
}

BOOST_AUTO_TEST_CASE(ReleasesOwnedProviderWithoutClearingReplacementHandle)
{
    s_providerCall = {};
    BuildXLDetoursTracing::ProviderRegistration registration = {};
    std::atomic<REGHANDLE> handle { 0 };
    constexpr GUID provider = {};
    BOOST_REQUIRE_EQUAL(BuildXLDetoursTracing::InitializeProvider(
        registration, handle, provider, RegisterProvider), ERROR_SUCCESS);
    BOOST_REQUIRE_EQUAL(handle.load(), RegisteredHandle);
    handle.store(BorrowedHandle);

    SetLastError(ERROR_RETRY);
    const ULONG result = BuildXLDetoursTracing::ReleaseProvider(
        registration, handle, UnregisterProvider);
    const DWORD lastError = GetLastError();

    BOOST_CHECK_EQUAL(result, ERROR_SUCCESS);
    BOOST_CHECK_EQUAL(lastError, ERROR_RETRY);
    BOOST_CHECK_EQUAL(handle.load(), BorrowedHandle);
    BOOST_CHECK_EQUAL(s_providerCall.RegisterCalls, 1U);
    BOOST_CHECK_EQUAL(s_providerCall.UnregisterCalls, 1U);
    BOOST_CHECK_EQUAL(s_providerCall.UnregisteredHandle, RegisteredHandle);
    BOOST_CHECK_EQUAL(s_providerCall.Sequence, "RU");
}

BOOST_AUTO_TEST_CASE(PublishesProviderOnlyAfterRegistrationCompletes)
{
    const ULONG results[] = { ERROR_SUCCESS, ERROR_ACCESS_DENIED };
    for (const ULONG registerResult : results)
    {
        BOOST_TEST_CONTEXT("registration result " << registerResult)
        {
            s_providerCall = {};
            s_providerCall.RegisterResult = registerResult;
            BuildXLDetoursTracing::ProviderRegistration registration = {};
            std::atomic<REGHANDLE> handle { 0 };
            s_providerCall.ActiveHandleForObservation = &handle;
            constexpr GUID provider = {};

            SetLastError(ERROR_TIMEOUT);
            const ULONG result = BuildXLDetoursTracing::InitializeProvider(
                registration, handle, provider, RegisterProvider);
            const DWORD lastError = GetLastError();
            const bool succeeded = registerResult == ERROR_SUCCESS;

            BOOST_CHECK_EQUAL(result, registerResult);
            BOOST_CHECK_EQUAL(lastError, ERROR_TIMEOUT);
            BOOST_CHECK(!s_providerCall.RegistersIntoActiveHandle);
            BOOST_CHECK_EQUAL(s_providerCall.HandleDuringRegistration, 0);
            BOOST_CHECK_EQUAL(handle.load(), succeeded ? RegisteredHandle : 0);
            BOOST_CHECK_EQUAL(registration.OwnedHandle, succeeded ? RegisteredHandle : 0);
            BOOST_CHECK_EQUAL(s_providerCall.RegisterCalls, 1U);

            BOOST_CHECK_EQUAL(BuildXLDetoursTracing::ReleaseProvider(
                registration, handle, UnregisterProvider), ERROR_SUCCESS);
            BOOST_CHECK_EQUAL(handle.load(), 0);
            BOOST_CHECK_EQUAL(s_providerCall.UnregisterCalls, succeeded ? 1U : 0U);
            s_providerCall.ActiveHandleForObservation = nullptr;
        }
    }
}

BOOST_AUTO_TEST_SUITE_END()
