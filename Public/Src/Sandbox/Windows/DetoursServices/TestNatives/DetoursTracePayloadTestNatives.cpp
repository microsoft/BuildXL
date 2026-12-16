// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "stdafx.h"

// Retain the production detach body without installing payload hooks in the test runner.
#define DllMain DetoursTracePayloadProductionDllMain
#include "DetoursServices.cpp"
#undef DllMain

/// Exercises the production payload detach body without installing hooks in the native test runner.
extern "C" BOOL WINAPI DetoursTracePayloadDetach()
{
    return DllProcessDetach();
}

/// Releases test tracing on DLL detach while leaving the test runner's process hooks untouched.
extern "C" BOOL WINAPI DllMain(HINSTANCE, ULONG reason, PVOID)
{
    if (reason == DLL_PROCESS_DETACH)
    {
        ReleaseProcessInjectionDiagnostics(
            BuildXLDetourTraceRelease,
            BuildXLDetourTraceMessage,
            DebuggerOutputDebugString);
    }

    return TRUE;
}
