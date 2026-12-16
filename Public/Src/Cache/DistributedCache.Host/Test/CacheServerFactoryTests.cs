// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#if NET6_0_OR_GREATER

using System;
using BuildXL.Cache.Host.Configuration;
using BuildXL.Cache.Host.Service.Internal;
using BuildXL.Launcher.Server;
using FluentAssertions;
using Xunit;

namespace BuildXL.Cache.Host.Test
{
    public class CacheServerFactoryTests
    {
        [Theory]
        [InlineData(false, typeof(LocalContentServerGrpcDotNetHost))]
        // The ASP.NET Core host maps the endpoints, so the server must not start its own host on the same port.
        [InlineData(true, typeof(CacheServerFactory.NoOpGrpcServerHost))]
        public void CreatesGrpcHostWhenNoneIsPassed(bool enableAspNetCoreGrpc, Type expectedHostType)
        {
            var distributedSettings = DistributedContentSettings.CreateDisabled();
            distributedSettings.EnableAspNetCoreGrpc = enableAspNetCoreGrpc;

            var host = CacheServerFactory.CreateGrpcHost(grpcHost: null, distributedSettings);

            host.Should().BeOfType(expectedHostType);
        }
    }
}

#endif
