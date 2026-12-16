// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <Windows.h>
#include <Evntprov.h>
#include <atomic>

namespace BuildXLDetoursTracing
{
    // Provider lifetime helpers used by the integration adapter, legacy fork tracing and native tests, including borrowed registrations.
    using RegisterProviderFunction = decltype(EventRegister);
    using UnregisterProviderFunction = decltype(EventUnregister);

    static_assert(ATOMIC_LLONG_LOCK_FREE == 2,
        "Provider handles must be lock-free during DLL teardown.");

    /// One-time registration outcome and owned handle; release unregisters only OwnedHandle, never a borrowed handle.
    struct ProviderRegistration
    {
        INIT_ONCE Once = INIT_ONCE_STATIC_INIT;
        ULONG Result = ERROR_SUCCESS;
        REGHANDLE OwnedHandle = 0;
    };

    /// Temporary callback arguments for InitializeProvider's synchronous one-time registration.
    struct ProviderRegistrationContext
    {
        ProviderRegistration& Registration;
        std::atomic<REGHANDLE>& Handle;
        const GUID& Provider;
        RegisterProviderFunction& Register;
    };

    /// INIT_ONCE callback that caches success or failure and registers only when no active handle is present.
    inline BOOL CALLBACK InitializeProviderOnce(PINIT_ONCE, PVOID parameter, PVOID*)
    {
        auto& context = *static_cast<ProviderRegistrationContext*>(parameter);
        if (context.Handle.load() == 0)
        {
            REGHANDLE registeredHandle = 0;
            context.Registration.Result =
                context.Register(&context.Provider, nullptr, nullptr, &registeredHandle);
            if (context.Registration.Result == ERROR_SUCCESS)
            {
                context.Registration.OwnedHandle = registeredHandle;
                context.Handle.store(registeredHandle);
            }
        }

        // Cache registration failure too, rather than asking INIT_ONCE to retry it.
        return TRUE;
    }

    /// Preserves GetLastError while returning the cached registration/API result; an existing handle is borrowed, not owned.
    inline ULONG InitializeProvider(
        ProviderRegistration& registration,
        std::atomic<REGHANDLE>& handle,
        const GUID& provider,
        RegisterProviderFunction& registerProvider)
    {
        const DWORD error = GetLastError();
        ProviderRegistrationContext context = { registration, handle, provider, registerProvider };
        const BOOL initialized =
            InitOnceExecuteOnce(&registration.Once, InitializeProviderOnce, &context, nullptr);
        const ULONG result = initialized ? registration.Result : GetLastError();
        SetLastError(error);
        return result;
    }

    /// Terminal release after users quiesce; unregisters only the owned handle and preserves GetLastError, returning the ETW result.
    inline ULONG ReleaseProvider(
        ProviderRegistration& registration,
        std::atomic<REGHANDLE>& handle,
        UnregisterProviderFunction& unregisterProvider)
    {
        const DWORD error = GetLastError();
        ULONG result = ERROR_SUCCESS;
        const REGHANDLE ownedHandle = registration.OwnedHandle;
        if (ownedHandle != 0)
        {
            result = unregisterProvider(ownedHandle);
            if (result == ERROR_SUCCESS)
            {
                if (handle.load() == ownedHandle)
                {
                    handle.store(0);
                }

                registration.OwnedHandle = 0;
            }
        }

        SetLastError(error);
        return result;
    }
}
