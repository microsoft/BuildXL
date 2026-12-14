// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics.CodeAnalysis;
using BuildXL.Cache.ContentStore.Distributed;
using BuildXL.Cache.ContentStore.Interfaces.Tracing;
using BuildXL.Cache.ContentStore.Service;
using BuildXL.Cache.ContentStore.Service.Grpc;
using BuildXL.Cache.ContentStore.Tracing.Internal;
using CLAP;
using ContentStore.Grpc;
using Grpc.Core;
using GrpcEnvironment = BuildXL.Cache.ContentStore.Service.Grpc.GrpcEnvironment;

namespace BuildXL.Cache.ContentStore.App
{
    internal sealed partial class Application
    {
        /// <summary>
        /// Attempt to connect to a grpc port and send 'Hello'
        /// </summary>
        [SuppressMessage("Microsoft.Performance", "CA1811:AvoidUncalledPrivateCode")]
        [Verb(Description = "Send 'Hello' to another CASaaS")]
        internal void Hello(
            string hash,
            [Required, Description("Machine to send Hello request to")] string host,
            [Description("GRPC port on the target machine"), DefaultValue(ServiceConfiguration.GrpcDisabledPort)] int grpcPort,
            [Description("Name of the memory mapped file used to share GRPC port. 'CASaaS GRPC port' if not specified.")] string grpcPortFileName)
        {
            try
            {
                Initialize();

                if (grpcPort == 0)
                {
                    grpcPort = Helpers.GetGrpcPortFromFile(_logger, grpcPortFileName);
                }

                // The .NET Framework build creates a Grpc.Core channel, which needs the gRPC environment.
                GrpcEnvironment.Initialize();

                var location = new MachineLocation(new UriBuilder("grpc", host, grpcPort).Uri);
                var _channel = GrpcChannelFactory.CreateChannel(
                    new OperationContext(new Context(_logger)),
                    new ChannelCreationOptions(location, GrpcCoreOptions: null, GrpcDotNetOptions: null),
                    channelType: nameof(Hello));
                var _client = new ContentServer.ContentServerClient(_channel);
                var helloResponse = _client.Hello(new HelloRequest(), new CallOptions(deadline: DateTime.UtcNow + TimeSpan.FromSeconds(2)));

                _logger.Always("Hello response {0}: {1}", helloResponse.Success ? "succeeded" : "failed", helloResponse.ToString());
            }
            catch (Exception e)
            {
                _logger.Always(e.ToString());
            }
        }
    }
}
