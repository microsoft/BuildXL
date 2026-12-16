// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

/// DETOUR_TRACE implementation used by pinned public Detours sources and BuildXL adapters; emits bounded ETW messages and preserves GetLastError.
/// Disabled tracing is a no-op.
void BuildXLDetourTrace(unsigned char level, const char* function, const char* format, ...);

#define BUILDXL_DETOUR_TRACE(...) BuildXLDetourTrace(5, __FUNCTION__, __VA_ARGS__)
#define DETOUR_TRACE(args) BUILDXL_DETOUR_TRACE args

#if DETOUR_DEBUG
#define DETOUR_BREAK() __debugbreak()
#else
#define DETOUR_BREAK()
#endif
