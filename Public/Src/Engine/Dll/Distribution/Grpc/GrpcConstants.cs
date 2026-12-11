// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Threading.Tasks;
using BuildXL.Distribution.Grpc;
using BuildXL.Utilities.Configuration;
using Google.Protobuf;
using Grpc.Core;

namespace BuildXL.Engine.Distribution.Grpc
{
    /// <summary>
    /// Strings to use as metadata keys and values
    /// </summary>
    internal static class GrpcMetadata
    {
        // Keys
        public const string IsUnrecoverableError = "isunrecoverableerror";
        public const string InvocationIdMismatch = "invocationidmismatch";
        public const string TraceIdKey = "traceid";
        public const string RelatedActivityIdKey = "relatedactivityid";
        public const string EnvironmentKey = "environment";
        public const string EngineVersionKey = "engineversion";
        public const string SenderKey = "sender";
        public const string AuthKey = "authorization";

        // Values
        public const string True = "1";
        public const string False = "0";
    }

    internal static class GrpcUtils
    {
        public readonly static RpcResponse EmptyResponse = new RpcResponse();

        public readonly static Task<RpcResponse> EmptyResponseTask = Task.FromResult(EmptyResponse);

        /// <summary>
        /// Returns a <see cref="ByteString"/> that is backed by the underlying byte array of <see cref="MemoryStream"/>
        /// This is an unsafe operation as the concurrent changes in the stream can cause problematic behaviors for the 
        /// consumers of <see cref="ByteString"/>.
        /// </summary>
        public static ByteString AsByteString(this MemoryStream stream)
        {
            return UnsafeByteOperations.UnsafeWrap(new ArraySegment<byte>(stream.GetBuffer(), 0, (int)stream.Length));
        }

        public static (Metadata headers, string traceId) InitializeHeaders(DistributedInvocationId invocationId)
        {
            string traceId = Guid.NewGuid().ToString("N").Substring(0, 5);
            var headers = new Metadata
            {
                { GrpcMetadata.TraceIdKey, traceId },
                { GrpcMetadata.RelatedActivityIdKey, invocationId.RelatedActivityId },
                { GrpcMetadata.EnvironmentKey, invocationId.Environment },
                { GrpcMetadata.EngineVersionKey, invocationId.EngineVersion },
                { GrpcMetadata.SenderKey, DistributionHelpers.MachineName }
            };

            return (headers, traceId);
        }
    }
}