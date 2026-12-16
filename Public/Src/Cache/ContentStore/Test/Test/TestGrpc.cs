// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using BuildXL.Cache.ContentStore.Service;
using BuildXL.Cache.ContentStore.Service.Grpc;
#if NET6_0_OR_GREATER
using BuildXL.Launcher.Server;
#endif
using Xunit;

namespace ContentStoreTest.Test
{
    /// <summary>
    /// The cache's gRPC server and clients require .NET, so .NET Framework test runs skip the tests that use them.
    /// </summary>
    public static class TestGrpc
    {
        /// <summary>
        /// Skips the current test on .NET Framework.
        /// </summary>
        public static void SkipIfUnsupported()
        {
#if !NET6_0_OR_GREATER
            Assert.Skip("The cache's gRPC server and clients require .NET.");
#endif
        }

        /// <summary>
        /// Creates the gRPC server host for a test cache server, or skips the current test on .NET Framework.
        /// </summary>
        public static IGrpcServerHost<LocalServerConfiguration> CreateServerHost()
        {
            SkipIfUnsupported();
#if NET6_0_OR_GREATER
            return new LocalContentServerGrpcDotNetHost();
#else
            return null;
#endif
        }
    }
}