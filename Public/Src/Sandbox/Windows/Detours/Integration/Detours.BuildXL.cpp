// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <Windows.h>
#include <Evntprov.h>
#include <initguid.h>
#include <stdarg.h>
#include <stdio.h>

#include "Detours.BuildXL.h"
#include "Detours.BuildXL.Trace.h"
#include "Detours.BuildXL.TraceMessage.h"
#include "Detours.BuildXL.TraceProvider.h"

// Provides BuildXL's ETW adapter implementation for pinned public Detours bridge/payload builds.

// {6BFBA0B6-A059-4ECA-B372-0B2E6A7821CC}
DEFINE_GUID(
    DetoursTraceProvider,
    0x6bfba0b6,
    0xa059,
    0x4eca,
    0xb3,
    0x72,
    0x0b,
    0x2e,
    0x6a,
    0x78,
    0x21,
    0xcc);

namespace
{
    std::atomic<REGHANDLE> s_detoursTraceHandle { 0 };
    BuildXLDetoursTracing::ProviderRegistration s_providerRegistration;
}

extern "C" void WINAPI DetourInit()
{
    REGHANDLE traceHandle = 0;
    const ULONG result = EventRegister(&DetoursTraceProvider, nullptr, nullptr, &traceHandle);
    s_detoursTraceHandle.store(traceHandle);
    if (result != ERROR_SUCCESS)
    {
        OutputDebugStringW(L"Failed to initialize Detours tracing (EventRegister failed)");
    }

    BuildXLDetourTrace(4, __FUNCTION__, "Detours initialized: Process ID %lu", GetCurrentProcessId());
}

ULONG WINAPI BuildXLDetourTraceInitialize()
{
    return BuildXLDetoursTracing::InitializeProvider(
        s_providerRegistration, s_detoursTraceHandle, DetoursTraceProvider, EventRegister);
}

ULONG WINAPI BuildXLDetourTraceRelease()
{
    return BuildXLDetoursTracing::ReleaseProvider(
        s_providerRegistration, s_detoursTraceHandle, EventUnregister);
}

BOOL WINAPI BuildXLDetourTraceEnabled(UCHAR level)
{
    return BuildXLDetoursTracing::IsEnabled(
        s_detoursTraceHandle.load(), level, EventProviderEnabled);
}

ULONG WINAPI BuildXLDetourTraceMessage(UCHAR level, PCWSTR message)
{
    return BuildXLDetoursTracing::WriteMessage(
        s_detoursTraceHandle.load(), level, message, EventProviderEnabled, EventWriteString);
}

void BuildXLDetourTrace(unsigned char level, const char* function, const char* format, ...)
{
    DWORD error = GetLastError();
    const REGHANDLE traceHandle = s_detoursTraceHandle.load();

    if (traceHandle == 0 || !EventProviderEnabled(traceHandle, level, ~0ULL))
    {
        SetLastError(error);
        return;
    }

    va_list args;
    va_start(args, format);

    char message[256];
    _vsnprintf_s(message, sizeof(message) / sizeof(message[0]), _TRUNCATE, format, args);
    va_end(args);

    wchar_t trace[320];
    _snwprintf_s(trace, sizeof(trace) / sizeof(trace[0]), _TRUNCATE, L"[%S]%S", function, message);
    EventWriteString(traceHandle, level, 0, trace);

    SetLastError(error);
}
