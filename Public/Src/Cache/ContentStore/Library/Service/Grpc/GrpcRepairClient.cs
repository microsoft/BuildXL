// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading.Tasks;
using BuildXL.Cache.ContentStore.Distributed;
using BuildXL.Cache.ContentStore.Interfaces.Results;
using BuildXL.Cache.ContentStore.Interfaces.Stores;
using BuildXL.Cache.ContentStore.Interfaces.Tracing;
using BuildXL.Cache.ContentStore.Logging;
using BuildXL.Cache.ContentStore.Tracing.Internal;
using ContentStore.Grpc;
using Grpc.Core;

// Can't rename ProtoBuf

namespace BuildXL.Cache.ContentStore.Service.Grpc
{
    /// <summary>
    /// An implementation of a CAS repair handling client based on GRPC.
    /// TODO: Consolidate with GrpcClient to deduplicate code. (bug 1365340)
    /// </summary>
    public class GrpcRepairClient : IShutdown<BoolResult>
    {
        private readonly ChannelBase _channel;
        private readonly ContentServer.ContentServerClient _client;

        /// <summary>
        /// Initializes a new instance of the <see cref="GrpcRepairClient" /> class.
        /// </summary>
        public GrpcRepairClient(uint grpcPort)
        {
            var channelOptions = new ChannelCreationOptions(
                MachineLocation.UnencryptedLocalCacheService.WithPort((int)grpcPort),
                GrpcEnvironment.GetClientOptions(),
                GrpcDotNetOptions: null);
            _channel = GrpcChannelFactory.CreateChannel(new OperationContext(new Context(NullLogger.Instance)), channelOptions, channelType: nameof(GrpcRepairClient));
            _client = new ContentServer.ContentServerClient(_channel);
        }

        /// <inheritdoc />
        public bool ShutdownCompleted { get; private set; }

        /// <inheritdoc />
        public bool ShutdownStarted { get; private set; }

        /// <summary>
        /// Triggers removal of local location from the content tracker.
        /// </summary>
        public async Task<BoolResult> RemoveFromTrackerAsync(Context context)
        {
            RemoveFromTrackerResponse response = await RunClientActionAndThrowIfFailedAsync(context, async () => await _client.RemoveFromTrackerAsync(new RemoveFromTrackerRequest { TraceId = context.TraceId }));

            if (response.Header.Succeeded)
            {
                return BoolResult.Success;
            }
            else
            {
                return new BoolResult(response.Header.ErrorMessage, response.Header.Diagnostics);
            }
        }

        /// <inheritdoc />
        public async Task<BoolResult> ShutdownAsync(Context context)
        {
            try
            {
                ShutdownStarted = true;
                await _channel.DisconnectAsync();
                ShutdownCompleted = true;
                return BoolResult.Success;
            }
            catch (Exception ex)
            {
                // Catching all exceptions, even ClientCanRetryExceptions, because the teardown steps aren't idempotent.
                // In the worst case, the shutdown call comes while the service is offline, the service never receives it,
                // and then the service times out the session 10 minutes later (by default).
                ShutdownCompleted = true;
                return new BoolResult(ex);
            }
        }

        private async Task<T> RunClientActionAndThrowIfFailedAsync<T>(Context context, Func<Task<T>> clientAction)
        {
            try
            {
                return await clientAction();
            }
            catch (RpcException ex)
            {
                if (ex.Status.StatusCode == StatusCode.Unavailable)
                {
                    throw new ClientCanRetryException(context, $"{nameof(GrpcRepairClient)} failed to detect running service");
                }

                throw new ClientCanRetryException(context, ex.ToString(), ex);
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Dispose(false);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (disposing)
            {
            }
        }
    }
}
