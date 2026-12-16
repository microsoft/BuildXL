// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#if defined(BUILDXL_DETOURS_BUILD_XL_FORK)
#include "target.h"
#endif

#include <Windows.h>

#if defined(BUILDXL_DETOURS_PINNED_PUBLIC)
#include <Detours.BuildXL.Trace.h>
#else
#include "tracing.h"
#endif

/// Test bridge entry exercising each build's ordinary trace path at the supplied level: pinned BuildXLDetourTrace or fork DETOUR_TRACE_LEVEL.
extern "C" void WINAPI DetoursTraceLegacyMessage(UCHAR level, PCWSTR message)
{
#if defined(BUILDXL_DETOURS_PINNED_PUBLIC)
    BuildXLDetourTrace(level, __FUNCTION__, "%ls", message);
#else
    DETOUR_TRACE_LEVEL(level, L"%ls", message);
#endif
}
