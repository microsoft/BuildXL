// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using BuildXL.Plugin.Grpc;
using BuildXL.Utilities.Core.Tasks;
using Grpc.Core;
using Grpc.Core.Interceptors;
using GrpcLogger = Grpc.Core.Logging.ILogger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BuildXL.Plugin
{
    /// <summary>
    /// Abstract class that implements <see cref="PluginService.PluginServiceBase" />.
    /// It handles Start, Stop, and SupportedOperation; derived classes implement the remaining operations.
    /// </summary>
    public abstract class PluginServiceServer : PluginService.PluginServiceBase, IDisposable
    {
        private IHost m_grpcDotNetServer;

        private readonly TaskSourceSlim<Unit> m_shutdownTask = TaskSourceSlim.Create<Unit>();

        /// <nodoc />
        public abstract IList<SupportedOperationResponse.Types.SupportedOperation> SupportedOperations { get; }

        /// <nodoc />
        public GrpcLogger Logger { get; }
        /// <nodoc />
        public int Port { get; }
        /// <nodoc />
        public Interceptor Interceptor { get; }
        /// <nodoc />
        public Task ShutdownCompletionTask => m_shutdownTask.Task;

        /// <summary>
        /// Constructor
        /// </summary>
        /// <param name="port"></param>
        /// <param name="logger"></param>
        public PluginServiceServer(int port, GrpcLogger logger)
        {
            Port = port;
            Logger = logger;

            Interceptor = new PluginGrpcInterceptor(Logger);
        }

        /// <nodoc />
        public void Start()
        {
            Logger.Info("Server started");
            m_grpcDotNetServer = Host.CreateDefaultBuilder()
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.ConfigureLogging(logging => logging.ClearProviders());
                    webBuilder.ConfigureKestrel(options =>
                    {
                        options.Limits.MaxRequestBodySize = null;
                        options.Listen(IPAddress.Loopback, Port, listenOptions => listenOptions.Protocols = HttpProtocols.Http2);
                    });
                    webBuilder.ConfigureServices(services =>
                    {
                        services.AddSingleton(this);
                        services.AddSingleton((PluginGrpcInterceptor)Interceptor);
                        services.AddGrpc(options =>
                        {
                            options.MaxSendMessageSize = int.MaxValue;
                            options.MaxReceiveMessageSize = int.MaxValue;
                            options.Interceptors.Add<PluginGrpcInterceptor>();
                        });
                    });
                    webBuilder.Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapGrpcService<PluginServiceServer>());
                    });
                })
                    .Build();
            m_grpcDotNetServer.StartAsync().GetAwaiter().GetResult();
        }

        /// <nodoc />
        private void RequestStop()
        {
            Logger.Info("Received request to stop");
            m_shutdownTask.SetResult(Unit.Void);
        }

        /// <nodoc />
        public void Dispose()
        {
            Logger.Info("Server Shutdown");
            m_grpcDotNetServer?.StopAsync().GetAwaiter().GetResult();
            m_grpcDotNetServer?.Dispose();
        }

        /// <nodoc />
        public override Task<PluginMessageResponse> Start(PluginMessage request, ServerCallContext context)
        {
            return HandleStart();
        }

        /// <nodoc />
        public override Task<PluginMessageResponse> Stop(PluginMessage request, ServerCallContext context)
        {
            return HandleStop();
        }

        /// <nodoc />
        public override Task<PluginMessageResponse> SupportedOperation(PluginMessage request, ServerCallContext context)
        {
            return HandleSupportedOperation();
        }

        /// <summary>
        /// Implementation of handling send method defined proto
        /// It handles the request based on <see cref="PluginMessage.PayloadCase" />
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        public override Task<PluginMessageResponse> Send(PluginMessage request, ServerCallContext context)
        {
            switch (request.PayloadCase)
            {
                case PluginMessage.PayloadOneofCase.LogParseMessage:
                    return HandleLogParse(request.LogParseMessage);
                case PluginMessage.PayloadOneofCase.ProcessResultMessage:
                    return ProcessResult(request.ProcessResultMessage);
                default:
                    return HandleUnknown();
            }
        }

        private Task<PluginMessageResponse> HandleStart()
        {
            //NOTE: this currently does nothing & the plugin "starts its own server"
            return Task.FromResult<PluginMessageResponse>(new PluginMessageResponse() { Status = true });
        }

        private Task<PluginMessageResponse> HandleStop()
        {
            RequestStop();
            return Task.FromResult<PluginMessageResponse>(new PluginMessageResponse() { Status = true });
        }

        private Task<PluginMessageResponse> HandleUnknown()
        {
            return Task.FromResult<PluginMessageResponse>(new PluginMessageResponse() { Status = false });
        }

        private Task<PluginMessageResponse> HandleSupportedOperation()
        {
            var supportedOperationResponse = new SupportedOperationResponse();
            supportedOperationResponse.Operation.AddRange(SupportedOperations);
            return Task.FromResult<PluginMessageResponse>(new PluginMessageResponse() { Status = true, SupportedOperationResponse = supportedOperationResponse });
        }

        /// <summary>
        /// Log Parse plugin server should implemented this method
        /// </summary>
        /// <param name="logParseMessage"></param>
        /// <returns>PluginMessageResponse should have LogParsedResult</returns>
        protected virtual Task<PluginMessageResponse> HandleLogParse(LogParseMessage logParseMessage)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Log Parse plugin server should implemented this method
        /// </summary>
        /// <param name="processResultMessage"></param>
        /// <returns>PluginMessageResponse should have ProcessResultMessageResponse</returns>
        protected virtual Task<PluginMessageResponse> ProcessResult(ProcessResultMessage processResultMessage)
        {
            throw new NotImplementedException();
        }
    }
}
