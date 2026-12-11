// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using BuildXL.Utilities.Instrumentation.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace BuildXL.Engine.Distribution.Grpc
{
    /// <summary>
    /// Worker server 
    /// </summary>
    public class GrpcWorkerServer : GrpcServer
    {
        private readonly GrpcWorker m_grpcWorker;

        /// <nodoc/>
        internal GrpcWorkerServer(LoggingContext loggingContext, IWorkerService workerService, DistributedInvocationId invocationId, GrpcEncryptionSettings encryptionSettings)
            : base(loggingContext, invocationId, encryptionSettings)
        {
            m_grpcWorker = new GrpcWorker(workerService);
        }

        /// <inheritdoc/>
        public override void Start(int port)
        {
            _ = StartKestrel(port,
                services => services.AddSingleton(m_grpcWorker),
                endpoints => endpoints.MapGrpcService<GrpcWorker>());
        }
    }
}