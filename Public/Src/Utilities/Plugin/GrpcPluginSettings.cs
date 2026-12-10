// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BuildXL.Plugin
{
    /// <nodoc />
    internal static class GrpcPluginSettings
    {
        /// <summary>
        /// The number of milliseconds before the request "expires" (referred to in gRPC as a "deadline").
        /// </summary>
        public const int RequestTimeoutInMilliSeconds = 30000; // 30s might be considered a little extreme at this point, but it will be monitored (and adjusted) before being used in production (OE: 9836612)
        /// <nodoc />
        public const int ConnectionTimeoutInMilliSeconds = 5000;
        /// <nodoc />
        public const string PluginRequestId = "req_id";
        /// <nodoc />
        public const string PluginRequestRetryCount = "req_retry_count";

        public const int MaxAttempts = 5;

        /// <summary>
        /// How often the client sends HTTP/2 PING frames to detect dead connections.
        /// </summary>
        public const int KeepAlivePingDelayInSeconds = 5;

        /// <summary>
        /// How long to wait for a PING acknowledgement before considering the connection dead.
        /// Total detection time = KeepAlivePingDelay + KeepAlivePingTimeout (≤ 20s).
        /// </summary>
        public const int KeepAlivePingTimeoutInSeconds = 15;
    }
}
