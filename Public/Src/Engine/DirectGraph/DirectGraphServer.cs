// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics.ContractsLight;
using System.Linq;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BuildXL.Engine.DirectGraph
{
    /// <summary>
    /// Hosts the DirectGraph protocol on a loopback gRPC endpoint.
    /// </summary>
    /// <remarks>
    /// Serves one graph: it accepts exactly one BuildGraph call and rejects any other. The DirectGraph resolver creates
    /// a server for each graph it constructs, starts it before it launches the emitter, and disposes it when the
    /// construction ends.
    /// </remarks>
    public sealed class DirectGraphServer : IDisposable
    {
        /// <summary>
        /// Maximum size, in bytes, of a single protocol message.
        /// </summary>
        /// <remarks>
        /// gRPC's default receive limit is 4 MB, which a single process pip with very many inputs or outputs can exceed. A
        /// client that limits the size of what it sends has to allow this much.
        /// </remarks>
        public const int MaxMessageLengthBytes = 256 * 1024 * 1024;

        // Bounds host startup, host shutdown, and the handler join; expiration is an error, not successful shutdown.
        private static readonly TimeSpan s_lifecycleTimeout = TimeSpan.FromSeconds(30);

        private readonly TimeSpan m_lifecycleTimeout;
        private readonly ServiceImplementation m_service;
        private readonly Lazy<Task> m_shutdown;
        private IHost m_host;

        /// <summary>
        /// Bound TCP port. Valid after <see cref="Start"/>.
        /// </summary>
        public int Port { get; private set; }

        /// <summary>
        /// Endpoint that should be passed to a DirectGraph client.
        /// </summary>
        public string Endpoint => $"{IPAddress.Loopback}:{Port}";

        /// <summary>
        /// Per-server capability passed only to the intended client. Never log this value.
        /// </summary>
        public string AuthenticationToken { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        /// <summary>
        /// Completes once the Complete operation has been handled and its response written. Never completes if the call
        /// ends without Complete or fails first.
        /// </summary>
        public Task Completion => m_service.Completion;

        /// <summary>
        /// Whether a BuildGraph stream was opened, even if it sent no operations.
        /// </summary>
        public bool HasAcceptedStream => m_service.HasAcceptedStream;

        /// <summary>
        /// Returns the first stream-level failure, including rejected additional calls.
        /// </summary>
        public bool TryGetFailure(out string error)
        {
            error = m_service.Failure;
            return error != null;
        }

        /// <nodoc />
        /// <param name="graphBuilder">Receives the operations.</param>
        /// <param name="onOperationReceived">
        /// Invoked as each operation arrives, before it is handled. Lets the caller track how long the emitter has
        /// been silent.
        /// </param>
        public DirectGraphServer(IDirectGraphGraphBuilder graphBuilder, Action<GraphOperation> onOperationReceived = null)
            : this(graphBuilder, s_lifecycleTimeout, onOperationReceived)
        {
        }

        /// <summary>
        /// Creates a server with a lifecycle deadline shared by startup, shutdown, and the handler join.
        /// </summary>
        public DirectGraphServer(IDirectGraphGraphBuilder graphBuilder, TimeSpan lifecycleTimeout, Action<GraphOperation> onOperationReceived = null)
        {
            Contract.Requires(graphBuilder != null);
            Contract.Requires(lifecycleTimeout > TimeSpan.Zero);

            m_lifecycleTimeout = lifecycleTimeout;
            m_service = new ServiceImplementation(graphBuilder, onOperationReceived, AuthenticationToken);
            m_shutdown = new Lazy<Task>(StopHostAsync);
        }

        /// <summary>
        /// Starts listening. A port of zero asks the operating system to select an available port.
        /// </summary>
        public void Start(int port = 0)
        {
            // Host.CreateDefaultBuilder is deliberately not used: its configuration, such as an appsettings.json in BuildXL's
            // working directory, can add Kestrel endpoints next to the loopback one.
            m_host = new HostBuilder()
                .ConfigureWebHost(webBuilder =>
                {
                    webBuilder.UseKestrel(options =>
                    {
                        options.Listen(IPAddress.Loopback, port, listenOptions => listenOptions.Protocols = HttpProtocols.Http2);
                    });
                    webBuilder.ConfigureServices(services =>
                    {
                        services.AddSingleton(m_service);
                        services.AddGrpc(options =>
                        {
                            options.MaxReceiveMessageSize = MaxMessageLengthBytes;
                            options.MaxSendMessageSize = MaxMessageLengthBytes;
                        });
                    });
                    webBuilder.Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapGrpcService<ServiceImplementation>());
                    });
                })
                .Build();

            using (var timeout = new CancellationTokenSource(m_lifecycleTimeout))
            {
                WaitForLifecycleAsync(m_host.StartAsync(timeout.Token), "startup", timeout.Token).GetAwaiter().GetResult();
            }

            // Kestrel picks the port when asked to listen on port 0, so read back the actual one.
            var address = m_host.Services
                .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<IServerAddressesFeature>()
                .Addresses.Single();
            Port = new Uri(address).Port;
            if (Port == 0)
            {
                throw new InvalidOperationException("The DirectGraph gRPC server started without a valid bound port.");
            }
        }

        /// <summary>
        /// Closes the endpoint, cancels calls still in flight, and waits for their graph handlers to finish.
        /// Throws if shutdown exceeds the lifecycle timeout. Can be called more than once.
        /// </summary>
        public Task ShutdownAsync() => m_shutdown.Value;

        /// <inheritdoc />
        public void Dispose() => ShutdownAsync().GetAwaiter().GetResult();

        private async Task StopHostAsync()
        {
            if (m_host == null)
            {
                return;
            }

            Task handlingComplete = m_service.StopAcceptingCalls();
            try
            {
                // Stopping with a token that is already canceled makes the host abort the calls still open instead of
                // waiting for them to end.
                await WaitForLifecycleAsync(m_host.StopAsync(new CancellationToken(canceled: true)), "host shutdown");
            }
            finally
            {
                try
                {
                    await WaitForLifecycleAsync(handlingComplete, "graph handler shutdown");
                }
                finally
                {
                    m_host.Dispose();
                }
            }
        }

        private async Task WaitForLifecycleAsync(Task task, string operation, CancellationToken timeoutCancellation = default)
        {
            try
            {
                await task.WaitAsync(m_lifecycleTimeout, timeoutCancellation);
            }
            catch (Exception e) when (e is TimeoutException || (e is OperationCanceledException && timeoutCancellation.IsCancellationRequested))
            {
                throw new TimeoutException($"DirectGraph server {operation} did not complete within {m_lifecycleTimeout.TotalSeconds} seconds.", e);
            }
        }

        private sealed class ServiceImplementation : DirectGraphService.DirectGraphServiceBase
        {
            // Kept short on purpose: operations decoded far ahead only wait in memory.
            private const int ReadAheadOperations = 16;
            private const int PendingResponses = 64;

            private readonly IDirectGraphGraphBuilder m_graphBuilder;
            private readonly byte[] m_authenticationToken;
            private readonly Action<GraphOperation> m_onOperationReceived;
            private readonly TaskCompletionSource<bool> m_completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> m_callFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly object m_callLifetimeLock = new();
            private bool m_stopping;
            private int m_calls;
            private string m_failure;

            public Task Completion => m_completion.Task;
            public bool HasAcceptedStream => Volatile.Read(ref m_calls) != 0;
            public string Failure => Volatile.Read(ref m_failure);

            public ServiceImplementation(IDirectGraphGraphBuilder graphBuilder, Action<GraphOperation> onOperationReceived, string authenticationToken)
            {
                m_graphBuilder = graphBuilder;
                m_onOperationReceived = onOperationReceived;
                m_authenticationToken = Encoding.UTF8.GetBytes(authenticationToken);
            }

            public Task StopAcceptingCalls()
            {
                lock (m_callLifetimeLock)
                {
                    m_stopping = true;
                    return HasAcceptedStream ? m_callFinished.Task : Task.CompletedTask;
                }
            }

            public override async Task BuildGraph(
                IAsyncStreamReader<GraphOperation> requestStream,
                IServerStreamWriter<GraphOperationResponse> responseStream,
                ServerCallContext context)
            {
                var tokens = context.RequestHeaders
                    .Where(entry => entry.Key == DirectGraphProtocol.AuthenticationTokenHeaderName)
                    .ToArray();
                if (tokens.Length != 1 || tokens[0].IsBinary ||
                    tokens[0].Value.Length != m_authenticationToken.Length ||
                    !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(tokens[0].Value), m_authenticationToken))
                {
                    // Unauthorized calls must neither reserve the stream nor change the legitimate client's result.
                    throw new RpcException(new Status(StatusCode.Unauthenticated, "A valid DirectGraph capability token is required."));
                }

                lock (m_callLifetimeLock)
                {
                    if (m_stopping)
                    {
                        throw new RpcException(new Status(StatusCode.Unavailable, "The DirectGraph server is shutting down."));
                    }

                    // The builder's operation and value ids belong to exactly one call.
                    if (Interlocked.Increment(ref m_calls) > 1)
                    {
                        const string Error = "This DirectGraph server has already accepted a BuildGraph call. A graph is built over exactly one stream.";
                        Interlocked.CompareExchange(ref m_failure, Error, null);
                        throw new RpcException(new Status(StatusCode.FailedPrecondition, Error));
                    }
                }

                try
                {
                    await BuildGraphCoreAsync(requestStream, responseStream, context);
                }
                finally
                {
                    m_callFinished.TrySetResult(true);
                }
            }

            private async Task BuildGraphCoreAsync(
                IAsyncStreamReader<GraphOperation> requestStream,
                IServerStreamWriter<GraphOperationResponse> responseStream,
                ServerCallContext context)
            {
                // Reading, handling and responding overlap, so an emitter that sends ahead is not held up by decoding or
                // by writing responses. Handling itself stays strictly sequential and in stream order.
                var operations = System.Threading.Channels.Channel.CreateBounded<GraphOperation>(
                    new BoundedChannelOptions(ReadAheadOperations) { SingleReader = true, SingleWriter = true });
                var responses = System.Threading.Channels.Channel.CreateBounded<(GraphOperationResponse Response, bool AnswersComplete)>(
                    new BoundedChannelOptions(PendingResponses) { SingleReader = true, SingleWriter = true });

                // A failure in any stage stops the other two.
                using var pipeline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                var reading = ReadAsync(requestStream, operations.Writer, pipeline.Token);
                var writing = WriteAsync(responseStream, responses.Reader, pipeline);
                bool completed = false;
                Exception handlingFailure = null;

                try
                {
                    // Once Complete's response is written nothing reads or writes the call any more, so an emitter tearing
                    // the call down as soon as it has that response cannot turn a finished graph into a failure.
                    while (!completed && await operations.Reader.WaitToReadAsync(pipeline.Token))
                    {
                        while (!completed && operations.Reader.TryRead(out var operation))
                        {
                            var response = await m_graphBuilder.HandleOperationAsync(operation, pipeline.Token);
                            completed = operation.OperationCase == GraphOperation.OperationOneofCase.Complete;
                            await responses.Writer.WriteAsync((response, completed), pipeline.Token);
                        }
                    }
                }
                catch (Exception e)
                {
                    handlingFailure = e;
                    await pipeline.CancelAsync();
                }

                responses.Writer.TryComplete();

                // Both stages use the call's streams, so neither may outlive this method.
                Exception writingFailure = await GetFailureAsync(writing);
                await reading;

                // Report what went wrong rather than the cancellation it caused in the other stages.
                var failure = handlingFailure is OperationCanceledException && writingFailure != null ? writingFailure : handlingFailure ?? writingFailure;
                if (failure != null)
                {
                    Interlocked.CompareExchange(ref m_failure, failure.Message, null);
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }

                // Every response, Complete's included, is on the wire before completion is signalled.
                if (completed)
                {
                    m_completion.TrySetResult(true);
                }
            }

            private static async Task<Exception> GetFailureAsync(Task task)
            {
                try
                {
                    await task;
                    return null;
                }
                catch (Exception e)
                {
                    return e;
                }
            }

            /// <summary>
            /// Never faults: a failure, including cancellation, completes the operations channel with it instead.
            /// </summary>
            private async Task ReadAsync(
                IAsyncStreamReader<GraphOperation> requestStream,
                ChannelWriter<GraphOperation> operations,
                CancellationToken cancellationToken)
            {
                try
                {
                    while (await requestStream.MoveNext(cancellationToken))
                    {
                        var operation = requestStream.Current;
                        m_onOperationReceived?.Invoke(operation);

                        await operations.WriteAsync(operation, cancellationToken);

                        // Nothing may follow Complete, so the stream is not read past it.
                        if (operation.OperationCase == GraphOperation.OperationOneofCase.Complete)
                        {
                            break;
                        }
                    }

                    operations.TryComplete();
                }
                catch (Exception e)
                {
                    operations.TryComplete(e);
                }
            }

            private static async Task WriteAsync(
                IServerStreamWriter<GraphOperationResponse> responseStream,
                ChannelReader<(GraphOperationResponse Response, bool AnswersComplete)> responses,
                CancellationTokenSource pipeline)
            {
                try
                {
                    while (await responses.WaitToReadAsync(pipeline.Token))
                    {
                        while (responses.TryRead(out var pending))
                        {
                            await responseStream.WriteAsync(pending.Response);
                            if (pending.AnswersComplete)
                            {
                                return;
                            }
                        }
                    }
                }
                catch
                {
                    await pipeline.CancelAsync();
                    throw;
                }
            }
        }
    }
}
