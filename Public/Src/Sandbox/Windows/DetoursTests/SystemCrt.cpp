// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#include "stdafx.h"

#include "SystemCrt.h"
#include <detours.h>
#include <fcntl.h>
#include <io.h>
#include <type_traits>

#pragma warning( disable : 4711 )
#pragma warning( disable : 26472 26410 26415 26485 26490 26493 26414 26446 26812 26440 )

int CallSystemCrtWrite()
{
    // This executable links a static CRT; exercise the system CRT used by dynamic-CRT tools.
    const std::unique_ptr<std::remove_pointer_t<HMODULE>, decltype(&FreeLibrary)> crt(
        LoadLibraryExW(L"ucrtbase.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32), FreeLibrary);
    if (!crt)
    {
        return static_cast<int>(GetLastError());
    }

    // GetProcAddress is untyped; use the CRT declarations for the exported functions' exact ABI.
#pragma warning(push)
#pragma warning(disable : 4191)
    const auto openFile = reinterpret_cast<decltype(&fopen_s)>(GetProcAddress(crt.get(), "fopen_s"));
    const auto writeFile = reinterpret_cast<decltype(&fwrite)>(GetProcAddress(crt.get(), "fwrite"));
    const auto closeFile = reinterpret_cast<decltype(&fclose)>(GetProcAddress(crt.get(), "fclose"));
#pragma warning(pop)

    if (openFile == nullptr || writeFile == nullptr || closeFile == nullptr)
    {
        return ERROR_PROC_NOT_FOUND;
    }

    FILE* file = nullptr;
    const int openError = openFile(&file, "SystemCrtWrite.txt", "wb");
    if (openError != 0)
    {
        return openError;
    }

    if (file == nullptr)
    {
        return ERROR_INVALID_HANDLE;
    }

    const char content[] = "system CRT file output\n";
    const bool written = writeFile(content, 1, sizeof(content) - 1, file) == sizeof(content) - 1;
    const int closeResult = closeFile(file);
    return written && closeResult == 0 ? ERROR_SUCCESS : ERROR_WRITE_FAULT;
}

int ReportCreateFileWEntries()
{
    // Apply the entry comparison that gates WinDetours2's x86 KernelBase CreateFileW hook.
    const HMODULE kernelBase = GetModuleHandleW(L"KernelBase.dll");
    if (kernelBase == nullptr)
    {
        return static_cast<int>(GetLastError());
    }

    const FARPROC kernelBaseCreateFileW = GetProcAddress(kernelBase, "CreateFileW");
    if (kernelBaseCreateFileW == nullptr)
    {
        return static_cast<int>(GetLastError());
    }

    const bool split = DetourCodeFromPointer(kernelBaseCreateFileW, nullptr)
        != DetourCodeFromPointer(::CreateFileW, nullptr);
    return printf("%s\n", split ? "split" : "shared") < 0 ? ERROR_WRITE_FAULT : ERROR_SUCCESS;
}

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
