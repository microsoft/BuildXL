// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#include "stdafx.h"

#include "SystemCrt.h"
#include <fcntl.h>
#include <io.h>
#include <type_traits>

#pragma warning( disable : 4711 )
#pragma warning( disable : 26472 26410 26415 26485 26490 26493 26414 26446 26812 26440 )

int CallSystemCrtBufferedStdout()
{
    // This executable links a static CRT; use the system CRT so its exit-time flush runs after the payload detaches.
    const std::unique_ptr<std::remove_pointer_t<HMODULE>, decltype(&FreeLibrary)> crt(
        LoadLibraryExW(L"msvcrt.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32), FreeLibrary);
    if (!crt)
    {
        return static_cast<int>(GetLastError());
    }

    // GetProcAddress is untyped; use the CRT declarations for the exported functions' exact ABI.
#pragma warning(push)
#pragma warning(disable : 4191)
    const auto openFile = reinterpret_cast<decltype(&_fdopen)>(GetProcAddress(crt.get(), "_fdopen"));
    const auto setMode = reinterpret_cast<decltype(&_setmode)>(GetProcAddress(crt.get(), "_setmode"));
    const auto setBuffer = reinterpret_cast<decltype(&setvbuf)>(GetProcAddress(crt.get(), "setvbuf"));
    const auto writeCharacter = reinterpret_cast<decltype(&fputc)>(GetProcAddress(crt.get(), "fputc"));
    const auto closeFile = reinterpret_cast<decltype(&fclose)>(GetProcAddress(crt.get(), "fclose"));
    const auto exitCrt = reinterpret_cast<decltype(&exit)>(GetProcAddress(crt.get(), "exit"));
#pragma warning(pop)

    if (openFile == nullptr || setMode == nullptr || setBuffer == nullptr ||
        writeCharacter == nullptr || closeFile == nullptr || exitCrt == nullptr)
    {
        return ERROR_PROC_NOT_FOUND;
    }

    const std::unique_ptr<FILE, decltype(&fclose)> output(openFile(1, "wb"), closeFile);
    if (!output)
    {
        return ERROR_INVALID_HANDLE;
    }

    constexpr int BufferSize = 512;
    if (setMode(1, _O_BINARY) == -1 || setBuffer(output.get(), nullptr, _IOFBF, BufferSize) != 0)
    {
        return ERROR_GEN_FAILURE;
    }

    // Two full buffers are written while running; only the exit-time flush writes the 250-byte tail.
    constexpr int CharacterCount = 2 * BufferSize + 250;
    for (int i = 0; i < CharacterCount; ++i)
    {
        if (writeCharacter('x', output.get()) == EOF)
        {
            return ERROR_WRITE_FAULT;
        }
    }

    // Keep the module and buffered stream alive until their originating CRT's normal exit.
    exitCrt(ERROR_SUCCESS);
    return ERROR_GEN_FAILURE;
}
