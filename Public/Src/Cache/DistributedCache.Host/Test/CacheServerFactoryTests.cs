// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.IO;
using BuildXL.Cache.ContentStore.Interfaces.FileSystem;
using BuildXL.Cache.ContentStore.Service;
using BuildXL.Cache.Host.Configuration;
using BuildXL.Cache.Host.Service.Internal;
using FluentAssertions;
using Xunit;

namespace BuildXL.Cache.Host.Test
{
    public class CacheServerFactoryTests
    {
        [Theory]
        [InlineData(null, false)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(null, true)]
        public void SelectsGrpcServer(bool? useGrpcDotNet, bool enableAspNetCoreGrpc)
        {
            var root = new AbsolutePath(Path.GetTempPath());
            var serviceConfiguration = new ServiceConfiguration(
                new Dictionary<string, AbsolutePath> { ["Default"] = root },
                root,
                gracefulShutdownSeconds: 0,
                grpcPort: 1234);
            var serviceSettings = new LocalCasServiceSettings { GrpcPort = 1234, UseGrpcDotNet = useGrpcDotNet };
            var distributedSettings = DistributedContentSettings.CreateDisabled();
            distributedSettings.EnableAspNetCoreGrpc = enableAspNetCoreGrpc;

            var configuration = CacheServerFactory.CreateLocalServerConfiguration(serviceSettings, serviceConfiguration, distributedSettings);

#if NET6_0_OR_GREATER
            // Grpc.Net is the default on .NET unless the ASP.NET Core host serves gRPC; an explicit setting wins.
            var expectGrpcDotNet = useGrpcDotNet ?? !enableAspNetCoreGrpc;
#else
            // .NET Framework only has the Grpc.Core server.
            var expectGrpcDotNet = false;
#endif
            configuration.UseGrpcDotNet.Should().Be(expectGrpcDotNet);
            configuration.InitializeGrpcCoreServer.Should().Be(!enableAspNetCoreGrpc && !expectGrpcDotNet);
        }
    }
}
