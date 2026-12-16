// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

// Exposes DetoursServices internals to the native unit tests: BuildXLTestNatives.dll exports them
// and the test executable imports them. Other consumers compile them as ordinary declarations.
#if defined(BUILDXL_DETOURS_TEST_EXPORTS)
#define BUILDXL_DETOURS_TEST_API __declspec(dllexport)
#elif defined(BUILDXL_DETOURS_TEST_IMPORTS)
#define BUILDXL_DETOURS_TEST_API __declspec(dllimport)
#else
#define BUILDXL_DETOURS_TEST_API
#endif
