// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <Detours.BuildXL.h>
#include <evntrace.h>
#include <evntcons.h>

#include <boost/mpl/list.hpp>

#include <cstddef>
#include <cstdio>
#include <cstring>
#include <future>
#include <limits>
#include <string>
#include <utility>
#include <vector>

#include "TemporaryFileTestFixture.h"

extern "C" BOOL WINAPI DetoursTracePayloadDetach();
extern "C" void WINAPI DetoursTraceLegacyMessage(UCHAR level, PCWSTR message);

BOOST_AUTO_TEST_SUITE(DetoursTraceProviderBindingTests)

namespace
{
    struct BuildXlForkTraceFixture
    {
        static constexpr PCWSTR BridgeLibraryName = L"DetoursTraceBridgeTestNatives.BuildXLFork.dll";
        static constexpr PCWSTR PayloadLibraryName = L"DetoursTracePayloadTestNatives.BuildXLFork.dll";
    };

    struct PinnedPublicTraceFixture
    {
        static constexpr PCWSTR BridgeLibraryName = L"DetoursTraceBridgeTestNatives.PinnedPublicDetours.dll";
        static constexpr PCWSTR PayloadLibraryName = L"DetoursTracePayloadTestNatives.PinnedPublicDetours.dll";
    };

    using NativeTraceFixtureTypes = boost::mpl::list<BuildXlForkTraceFixture, PinnedPublicTraceFixture>;

    constexpr GUID Provider = {
        0x6bfba0b6, 0xa059, 0x4eca,
        { 0xb3, 0x72, 0x0b, 0x2e, 0x6a, 0x78, 0x21, 0xcc }
    };

    ULONG CurrentProcessProviderCount()
    {
        GUID provider = Provider;
        std::vector<BYTE> buffer(4096);
        ULONG length = 0;
        ULONG status = ERROR_INSUFFICIENT_BUFFER;
        for (unsigned attempt = 0; attempt != 4 && status == ERROR_INSUFFICIENT_BUFFER; ++attempt)
        {
            BOOST_REQUIRE_LE(buffer.size(), static_cast<size_t>((std::numeric_limits<ULONG>::max)()));
            status = EnumerateTraceGuidsEx(
                TraceGuidQueryInfo,
                &provider,
                sizeof(provider),
                buffer.data(),
                static_cast<ULONG>(buffer.size()),
                &length);
            if (status == ERROR_INSUFFICIENT_BUFFER)
            {
                BOOST_REQUIRE_GT(length, buffer.size());
                buffer.resize(length);
            }
        }

        if (status == ERROR_WMI_GUID_NOT_FOUND)
        {
            return 0;
        }

        BOOST_REQUIRE_EQUAL(status, ERROR_SUCCESS);
        BOOST_REQUIRE_GE(length, sizeof(TRACE_GUID_INFO));
        BOOST_REQUIRE_LE(length, buffer.size());
        TRACE_GUID_INFO info = {};
        std::memcpy(&info, buffer.data(), sizeof(info));

        const DWORD pid = GetCurrentProcessId();
        ULONG count = 0;
        size_t offset = sizeof(info);
        for (ULONG index = 0; index != info.InstanceCount; ++index)
        {
            BOOST_REQUIRE_LE(offset, static_cast<size_t>(length));
            TRACE_PROVIDER_INSTANCE_INFO instance = {};
            BOOST_REQUIRE_LE(sizeof(instance), static_cast<size_t>(length) - offset);
            std::memcpy(&instance, buffer.data() + offset, sizeof(instance));
            if (instance.Pid == pid && (instance.Flags & TRACE_PROVIDER_FLAG_PRE_ENABLE) == 0)
            {
                ++count;
            }

            if (index + 1 != info.InstanceCount)
            {
                BOOST_REQUIRE_GE(instance.NextOffset, sizeof(instance));
                BOOST_REQUIRE_LE(instance.NextOffset, static_cast<size_t>(length) - offset);
                offset += instance.NextOffset;
            }
        }

        return count;
    }

    class LoadedBridge
    {
    public:
        explicit LoadedBridge(PCWSTR libraryName)
        {
            std::vector<wchar_t> path(32768);
            const DWORD length = GetModuleFileNameW(
                nullptr, path.data(), static_cast<DWORD>(path.size()));
            BOOST_REQUIRE(length != 0);
            BOOST_REQUIRE(length < path.size());
            std::wstring libraryPath(path.data(), length);
            const size_t separator = libraryPath.find_last_of(L"\\/");
            BOOST_REQUIRE(separator != std::wstring::npos);
            libraryPath.resize(separator + 1);
            libraryPath.append(libraryName);

            m_module = LoadLibraryExW(
                libraryPath.c_str(),
                nullptr,
                LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
            const DWORD error = GetLastError();
            BOOST_REQUIRE_MESSAGE(m_module != nullptr, "LoadLibraryExW failed: " << error);
        }

        ~LoadedBridge()
        {
            if (m_module != nullptr)
            {
                FreeLibrary(m_module);
            }
        }

        void Unload()
        {
            if (m_module != nullptr)
            {
                const BOOL released = FreeLibrary(m_module);
                const DWORD error = GetLastError();
                BOOST_REQUIRE_MESSAGE(released != FALSE, "FreeLibrary failed: " << error);
                m_module = nullptr;
            }
        }

        HMODULE Module() const noexcept
        {
            return m_module;
        }

        LoadedBridge(const LoadedBridge&) = delete;
        LoadedBridge& operator=(const LoadedBridge&) = delete;
        LoadedBridge(LoadedBridge&&) = delete;
        LoadedBridge& operator=(LoadedBridge&&) = delete;

    private:
        HMODULE m_module = nullptr;
    };

    FARPROC GetBridgeExport(HMODULE module, PCSTR name)
    {
        FARPROC function = GetProcAddress(module, name);
        const DWORD error = GetLastError();
        BOOST_REQUIRE_MESSAGE(function != nullptr, "GetProcAddress(" << name << ") failed: " << error);
        return function;
    }

    struct TraceMessageObservation
    {
        const std::wstring& Message;
        DWORD ProcessId;
        UCHAR Level;
        ULONG ProviderEvents = 0;
        ULONG MatchingEvents = 0;

        static void WINAPI Observe(EVENT_RECORD* event) noexcept
        {
            if (!IsEqualGUID(event->EventHeader.ProviderId, Provider))
            {
                return;
            }

            auto& observation = *static_cast<TraceMessageObservation*>(event->UserContext);
            ++observation.ProviderEvents;
            const size_t bytes = (observation.Message.size() + 1) * sizeof(wchar_t);
            if (event->EventHeader.ProcessId == observation.ProcessId
                && event->EventHeader.EventDescriptor.Level == observation.Level
                && (event->EventHeader.Flags & EVENT_HEADER_FLAG_STRING_ONLY) != 0
                && event->UserDataLength == bytes
                && event->UserData != nullptr
                && std::memcmp(event->UserData, observation.Message.c_str(), bytes) == 0)
            {
                ++observation.MatchingEvents;
            }
        }
    };

    class PrivateTraceSession
    {
    public:
        PrivateTraceSession() = default;

        ~PrivateTraceSession()
        {
            if (m_consumer != INVALID_PROCESSTRACE_HANDLE)
            {
                const ULONG result = CloseTrace(m_consumer);
                if (result != ERROR_SUCCESS)
                {
                    std::fprintf(stderr, "CloseTrace cleanup failed: %lu\n", result);
                }
            }

            if (m_session != 0)
            {
                const ULONG result = StopSession();
                if (result != ERROR_SUCCESS)
                {
                    std::fprintf(stderr, "ControlTraceW cleanup failed: %lu\n", result);
                }
            }
        }

        void Start(const DetoursTestUtilities::TemporaryFile& file)
        {
            const std::wstring name = L"BuildXL.Detours.NativeTraceMessage."
                + std::to_wstring(GetCurrentProcessId());
            BOOST_REQUIRE_LT(name.size(), _countof(m_properties.LoggerName));
            BOOST_REQUIRE_LT(file.Path().size(), _countof(m_properties.LogFileName));
            std::memcpy(
                m_properties.LogFileName,
                file.Path().c_str(),
                (file.Path().size() + 1) * sizeof(wchar_t));

            auto& properties = m_properties.Values;
            properties.Wnode.BufferSize = static_cast<ULONG>(sizeof(m_properties));
            properties.Wnode.Guid = Provider;
            properties.Wnode.ClientContext = 1;
            properties.Wnode.Flags = WNODE_FLAG_TRACED_GUID;
            properties.BufferSize = 8;
            properties.MinimumBuffers = 2;
            properties.MaximumBuffers = 2;
            properties.MaximumFileSize = 1;
            properties.LogFileMode = EVENT_TRACE_FILE_MODE_SEQUENTIAL
                | EVENT_TRACE_PRIVATE_LOGGER_MODE
                | EVENT_TRACE_PRIVATE_IN_PROC
                | EVENT_TRACE_NO_PER_PROCESSOR_BUFFERING;
            properties.LoggerNameOffset = static_cast<ULONG>(offsetof(Properties, LoggerName));
            properties.LogFileNameOffset = static_cast<ULONG>(offsetof(Properties, LogFileName));

            TRACEHANDLE session = 0;
            const ULONG result = StartTraceW(&session, name.c_str(), &properties);
            if (result == ERROR_SUCCESS)
            {
                m_session = session;
            }

            BOOST_REQUIRE_EQUAL(result, ERROR_SUCCESS);
            BOOST_REQUIRE_NE(m_session, 0);
            BOOST_REQUIRE_EQUAL(
                EnableTraceEx2(
                    m_session,
                    &Provider,
                    EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    TRACE_LEVEL_VERBOSE,
                    ~0ULL,
                    0,
                    5000,
                    nullptr),
                ERROR_SUCCESS);
        }

        void Stop()
        {
            BOOST_REQUIRE_NE(m_session, 0);
            BOOST_REQUIRE_EQUAL(StopSession(), ERROR_SUCCESS);
            BOOST_CHECK_EQUAL(m_properties.Values.EventsLost, 0);
            BOOST_CHECK_EQUAL(m_properties.Values.LogBuffersLost, 0);
        }

        void Read(TraceMessageObservation& observation)
        {
            BOOST_REQUIRE_EQUAL(m_session, 0);
            EVENT_TRACE_LOGFILEW logfile;
            ZeroMemory(&logfile, sizeof(logfile));
            logfile.LogFileName = m_properties.LogFileName;
            logfile.ProcessTraceMode = PROCESS_TRACE_MODE_EVENT_RECORD;
            logfile.EventRecordCallback = TraceMessageObservation::Observe;
            logfile.Context = &observation;
            m_consumer = OpenTraceW(&logfile);
            const DWORD error = GetLastError();
            BOOST_REQUIRE_MESSAGE(
                m_consumer != INVALID_PROCESSTRACE_HANDLE,
                "OpenTraceW failed: " << error);

            const ULONG result = ProcessTrace(&m_consumer, 1, nullptr, nullptr);
            const ULONG closeResult = CloseTrace(m_consumer);
            if (closeResult == ERROR_SUCCESS)
            {
                m_consumer = INVALID_PROCESSTRACE_HANDLE;
            }

            BOOST_CHECK_EQUAL(closeResult, ERROR_SUCCESS);
            BOOST_REQUIRE_EQUAL(result, ERROR_SUCCESS);
        }

        PrivateTraceSession(const PrivateTraceSession&) = delete;
        PrivateTraceSession& operator=(const PrivateTraceSession&) = delete;
        PrivateTraceSession(PrivateTraceSession&&) = delete;
        PrivateTraceSession& operator=(PrivateTraceSession&&) = delete;

    private:
        ULONG StopSession() noexcept
        {
            m_properties.Values.LogFileNameOffset = 0;
            m_properties.Values.Wnode.Flags = WNODE_FLAG_TRACED_GUID;
            const ULONG result = ControlTraceW(
                m_session, nullptr, &m_properties.Values, EVENT_TRACE_CONTROL_STOP);
            if (result == ERROR_SUCCESS)
            {
                m_session = 0;
            }

            return result;
        }

        struct Properties
        {
            EVENT_TRACE_PROPERTIES Values = {};
            wchar_t LoggerName[128] = {};
            wchar_t LogFileName[1024] = {};
        };

        Properties m_properties;
        TRACEHANDLE m_session = 0;
        TRACEHANDLE m_consumer = INVALID_PROCESSTRACE_HANDLE;
    };
}

BOOST_AUTO_TEST_CASE_TEMPLATE(RegistersAndReleasesSelectedNativeProvider, TFixture, NativeTraceFixtureTypes)
{
    const ULONG baseline = CurrentProcessProviderCount();
    {
        LoadedBridge bridge(TFixture::BridgeLibraryName);
        BOOST_REQUIRE(bridge.Module() == GetModuleHandleW(TFixture::BridgeLibraryName));
        BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);
        const auto initialize = reinterpret_cast<decltype(BuildXLDetourTraceInitialize)*>(
            GetBridgeExport(bridge.Module(), "BuildXLDetourTraceInitialize"));
        const auto release = reinterpret_cast<decltype(BuildXLDetourTraceRelease)*>(
            GetBridgeExport(bridge.Module(), "BuildXLDetourTraceRelease"));

        SetLastError(ERROR_RETRY);
        const ULONG firstResult = initialize();
        const DWORD firstError = GetLastError();
        BOOST_REQUIRE_EQUAL(firstResult, ERROR_SUCCESS);
        BOOST_CHECK_EQUAL(firstError, ERROR_RETRY);
        BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline + 1);

        SetLastError(ERROR_TIMEOUT);
        const ULONG secondResult = initialize();
        const DWORD secondError = GetLastError();
        BOOST_CHECK_EQUAL(secondResult, ERROR_SUCCESS);
        BOOST_CHECK_EQUAL(secondError, ERROR_TIMEOUT);
        BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline + 1);

        SetLastError(ERROR_ACCESS_DENIED);
        const ULONG releaseResult = release();
        const DWORD releaseError = GetLastError();
        BOOST_CHECK_EQUAL(releaseResult, ERROR_SUCCESS);
        BOOST_CHECK_EQUAL(releaseError, ERROR_ACCESS_DENIED);
        BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);
        bridge.Unload();
    }

    BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);
}

BOOST_AUTO_TEST_CASE_TEMPLATE(ReleasesOwnedProviderWhenBridgeUnloads, TFixture, NativeTraceFixtureTypes)
{
    const ULONG baseline = CurrentProcessProviderCount();
    LoadedBridge bridge(TFixture::BridgeLibraryName);
    BOOST_REQUIRE(bridge.Module() == GetModuleHandleW(TFixture::BridgeLibraryName));
    BOOST_REQUIRE_EQUAL(CurrentProcessProviderCount(), baseline);
    const auto initialize = reinterpret_cast<decltype(BuildXLDetourTraceInitialize)*>(
        GetBridgeExport(bridge.Module(), "BuildXLDetourTraceInitialize"));

    const ULONG result = initialize();
    BOOST_REQUIRE_EQUAL(result, ERROR_SUCCESS);
    BOOST_REQUIRE_EQUAL(CurrentProcessProviderCount(), baseline + 1);

    bridge.Unload();
    BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);
}

BOOST_AUTO_TEST_CASE_TEMPLATE(SharesProviderAcrossAsyncAcquisitionsBeforeUnload, TFixture, NativeTraceFixtureTypes)
{
    const ULONG baseline = CurrentProcessProviderCount();
    LoadedBridge bridge(TFixture::BridgeLibraryName);
    BOOST_REQUIRE(bridge.Module() == GetModuleHandleW(TFixture::BridgeLibraryName));
    BOOST_REQUIRE_EQUAL(CurrentProcessProviderCount(), baseline);
    const auto initialize = reinterpret_cast<decltype(BuildXLDetourTraceInitialize)*>(
        GetBridgeExport(bridge.Module(), "BuildXLDetourTraceInitialize"));

    // Abandon the gate before joining workers if a launch fails.
    std::vector<std::future<std::pair<ULONG, DWORD>>> requests;
    requests.reserve(16);
    std::promise<void> start;
    const auto ready = start.get_future().share();
    for (unsigned index = 0; index != 16; ++index)
    {
        requests.push_back(std::async(std::launch::async, [initialize, ready]()
        {
            ready.get();
            SetLastError(ERROR_TIMEOUT);
            const ULONG result = initialize();
            const DWORD error = GetLastError();
            return std::make_pair(result, error);
        }));
    }

    BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);
    start.set_value();
    for (auto& request : requests)
    {
        const auto result = request.get();
        BOOST_CHECK_EQUAL(result.first, ERROR_SUCCESS);
        BOOST_CHECK_EQUAL(result.second, ERROR_TIMEOUT);
    }

    BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline + 1);
    bridge.Unload();
    BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);
}

BOOST_AUTO_TEST_CASE_TEMPLATE(CollectsCompleteMessageFromSelectedNativeProvider, TFixture, NativeTraceFixtureTypes)
{
    const ULONG baseline = CurrentProcessProviderCount();
    LoadedBridge bridge(TFixture::BridgeLibraryName);
    BOOST_REQUIRE(bridge.Module() == GetModuleHandleW(TFixture::BridgeLibraryName));
    const auto initialize = reinterpret_cast<decltype(BuildXLDetourTraceInitialize)*>(
        GetBridgeExport(bridge.Module(), "BuildXLDetourTraceInitialize"));
    const auto enabled = reinterpret_cast<decltype(BuildXLDetourTraceEnabled)*>(
        GetBridgeExport(bridge.Module(), "BuildXLDetourTraceEnabled"));
    const auto write = reinterpret_cast<decltype(BuildXLDetourTraceMessage)*>(
        GetBridgeExport(bridge.Module(), "BuildXLDetourTraceMessage"));
    BOOST_REQUIRE_EQUAL(initialize(), ERROR_SUCCESS);

    DetoursTestUtilities::TemporaryFile file;
    PrivateTraceSession trace;
    trace.Start(file);
    SetLastError(ERROR_TIMEOUT);
    const BOOL isEnabled = enabled(TRACE_LEVEL_INFORMATION);
    const DWORD queryError = GetLastError();
    BOOST_REQUIRE(isEnabled != FALSE);
    BOOST_CHECK_EQUAL(queryError, ERROR_TIMEOUT);

    const std::wstring message = L"BuildXL Detours complete native message: "
        + std::wstring(1024, L'P') + L" :end";
    SetLastError(ERROR_RETRY);
    const ULONG result = write(TRACE_LEVEL_INFORMATION, message.c_str());
    const DWORD writeError = GetLastError();
    BOOST_CHECK_EQUAL(result, ERROR_SUCCESS);
    BOOST_CHECK_EQUAL(writeError, ERROR_RETRY);

    trace.Stop();
    TraceMessageObservation observation = {message, GetCurrentProcessId(), TRACE_LEVEL_INFORMATION};
    trace.Read(observation);
    BOOST_CHECK_GE(observation.ProviderEvents, 1);
    BOOST_CHECK_EQUAL(observation.MatchingEvents, 1);
    file.Delete();
    bridge.Unload();
    BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);
}

BOOST_AUTO_TEST_CASE_TEMPLATE(CollectsLegacyMessageAfterNewProviderAcquisition, TFixture, NativeTraceFixtureTypes)
{
    const ULONG baseline = CurrentProcessProviderCount();
    LoadedBridge bridge(TFixture::BridgeLibraryName);
    BOOST_REQUIRE(bridge.Module() == GetModuleHandleW(TFixture::BridgeLibraryName));
    BOOST_REQUIRE_EQUAL(CurrentProcessProviderCount(), baseline);
    const auto initialize = reinterpret_cast<decltype(BuildXLDetourTraceInitialize)*>(
        GetBridgeExport(bridge.Module(), "BuildXLDetourTraceInitialize"));
    const auto write = reinterpret_cast<decltype(DetoursTraceLegacyMessage)*>(
        GetBridgeExport(bridge.Module(), "DetoursTraceLegacyMessage"));
    BOOST_REQUIRE_EQUAL(initialize(), ERROR_SUCCESS);
    BOOST_REQUIRE_EQUAL(CurrentProcessProviderCount(), baseline + 1);

    const std::wstring message = L"BuildXL Detours legacy reader after new acquisition: 67";
    const std::wstring expectedMessage = L"[DetoursTraceLegacyMessage]" + message;
    DetoursTestUtilities::TemporaryFile file;
    PrivateTraceSession trace;
    trace.Start(file);
    SetLastError(ERROR_TIMEOUT);
    write(TRACE_LEVEL_INFORMATION, message.c_str());
    const DWORD writeError = GetLastError();
    BOOST_CHECK_EQUAL(writeError, ERROR_TIMEOUT);

    trace.Stop();
    TraceMessageObservation observation = {expectedMessage, GetCurrentProcessId(), TRACE_LEVEL_INFORMATION};
    trace.Read(observation);
    BOOST_CHECK_GE(observation.ProviderEvents, 1);
    BOOST_CHECK_EQUAL(observation.MatchingEvents, 1);
    file.Delete();
    bridge.Unload();
    BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);
}

BOOST_AUTO_TEST_CASE_TEMPLATE(ReleasesNewProviderFromPayloadDetachBeforeUnload, TFixture, NativeTraceFixtureTypes)
{
    const ULONG baseline = CurrentProcessProviderCount();
    LoadedBridge payload(TFixture::PayloadLibraryName);
    BOOST_REQUIRE(payload.Module() == GetModuleHandleW(TFixture::PayloadLibraryName));
    BOOST_REQUIRE_EQUAL(CurrentProcessProviderCount(), baseline);
    const auto initialize = reinterpret_cast<decltype(BuildXLDetourTraceInitialize)*>(
        GetBridgeExport(payload.Module(), "BuildXLDetourTraceInitialize"));
    const auto detach = reinterpret_cast<decltype(DetoursTracePayloadDetach)*>(
        GetBridgeExport(payload.Module(), "DetoursTracePayloadDetach"));

    BOOST_REQUIRE_EQUAL(initialize(), ERROR_SUCCESS);
    BOOST_REQUIRE_EQUAL(CurrentProcessProviderCount(), baseline + 1);
    BOOST_CHECK(detach() != FALSE);
    BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);

    payload.Unload();
    BOOST_CHECK_EQUAL(CurrentProcessProviderCount(), baseline);
}

BOOST_AUTO_TEST_SUITE_END()
