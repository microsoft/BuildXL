// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

// ETW-based tracing support
// Note that ETW-based tracing is a BuildXL-specific addition to the MSR library.

#include "target.h"
#include <Windows.h>
#include <Evntprov.h>
#include <stdio.h>

// This is the compilation unit which actually defines rather than declares tracing GUIDs
#include <initguid.h>
#include "tracing.h"

#include "Detours.BuildXL.h"
#include "Detours.BuildXL.TraceMessage.h"
#include "Detours.BuildXL.TraceProvider.h"

std::atomic<REGHANDLE> g_DetoursTraceHandle { 0 };

namespace
{
    BuildXLDetoursTracing::ProviderRegistration s_providerRegistration;
}

void DetourInitTracing() {
    REGHANDLE traceHandle = 0;
    const ULONG result = EventRegister(&DetoursTraceProvider, /*EnableCallback*/ NULL, /*CallbackContext*/ NULL, &traceHandle);
    g_DetoursTraceHandle.store(traceHandle);
    if (result != 0) {
        OutputDebugStringW(L"Failed to initialize Detours tracing (EventRegister failed)");
    }
}

ULONG WINAPI BuildXLDetourTraceInitialize()
{
    return BuildXLDetoursTracing::InitializeProvider(
        s_providerRegistration, g_DetoursTraceHandle, DetoursTraceProvider, EventRegister);
}

ULONG WINAPI BuildXLDetourTraceRelease()
{
    return BuildXLDetoursTracing::ReleaseProvider(
        s_providerRegistration, g_DetoursTraceHandle, EventUnregister);
}

BOOL WINAPI BuildXLDetourTraceEnabled(UCHAR level)
{
    return BuildXLDetoursTracing::IsEnabled(
        g_DetoursTraceHandle.load(), level, EventProviderEnabled);
}

ULONG WINAPI BuildXLDetourTraceMessage(UCHAR level, PCWSTR message)
{
    return BuildXLDetoursTracing::WriteMessage(
        g_DetoursTraceHandle.load(), level, message, EventProviderEnabled, EventWriteString);
}

void DetourTraceStringFormat(UCHAR level, LPCWSTR format, ...) {
    DWORD error = GetLastError();
    const REGHANDLE traceHandle = g_DetoursTraceHandle.load();

    if (traceHandle == 0 || !EventProviderEnabled(traceHandle, level, ~0U)) {
        SetLastError(error);
        return;
    }

    va_list argptr;
    va_start(argptr, format);

    wchar_t buf[256];
    _vsnwprintf_s(buf, _TRUNCATE, format, argptr);
    EventWriteString(traceHandle, level, /*keyword*/ 0, buf);
    SetLastError(error);
}
