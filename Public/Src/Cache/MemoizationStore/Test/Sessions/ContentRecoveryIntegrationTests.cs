// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BuildXL.Cache.ContentStore.Hashing;
using BuildXL.Cache.ContentStore.Interfaces.Results;
using BuildXL.Cache.ContentStore.Interfaces.Sessions;
using BuildXL.Cache.ContentStore.Interfaces.Stores;
using BuildXL.Cache.ContentStore.Interfaces.Tracing;
using BuildXL.Cache.ContentStore.Logging;
using BuildXL.Cache.ContentStore.Tracing.Internal;
using BuildXL.Cache.ContentStore.UtilitiesCore;
using BuildXL.Cache.Host.Configuration;
using BuildXL.Cache.MemoizationStore.Interfaces.Results;
using BuildXL.Cache.MemoizationStore.Interfaces.Sessions;
using BuildXL.Cache.MemoizationStore.Sessions;
using BuildXL.Cache.MemoizationStore.Stores;
using BuildXL.Cache.ContentStore.Distributed.MetadataService;
using BuildXL.Cache.ContentStore.Distributed.NuCache;
using Xunit;

#nullable enable

namespace BuildXL.Cache.MemoizationStore.Test.Sessions
{
    /// <summary>
    /// Integration tests verifying the full content recovery notification chain:
    /// OneLevelCacheSession.NotifyContentDeletedAsync → DatabaseMemoizationSession.NotifyContentDeletedAsync
    /// → MetadataStoreMemoizationDatabase.ContentNotFoundOnPlaceAsync → NotifyAssociatedContentWasNotFoundAsync.
    /// </summary>
    public class ContentRecoveryIntegrationTests
    {
        [Fact]
        public async Task FullChainOneLevelCacheSessionDelegatesToDatabaseMemoizationSession()
        {
            var context = new Context(NullLogger.Instance);
            var operationContext = new OperationContext(context);

            var mockStore = new MockMetadataStoreWithPinNotification();
            var config = new MetadataStoreMemoizationDatabaseConfiguration
            {
                EnableContentRecoveryOnPlaceFailure = true,
            };

            var memoDb = new MetadataStoreMemoizationDatabase(mockStore, config);
            var dbMemoStore = new DatabaseMemoizationStore(memoDb);

            var startupResult = await dbMemoStore.StartupAsync(context);
            Assert.True(startupResult.Succeeded);

            try
            {
                // Create a real DatabaseMemoizationSession
                var createResult = dbMemoStore.CreateSession(context, "test", contentSession: null!, automaticallyOverwriteContentHashLists: true);
                Assert.True(createResult.Succeeded);

                var memoSession = createResult.Session!;
                _ = await memoSession.StartupAsync(context);

                // Wrap in OneLevelCacheSession (the way OneLevelCache does it)
                var contentSession = new MinimalContentSession();
                var oneLevelSession = new OneLevelCacheSession(
                    parent: null, name: "test", implicitPin: ImplicitPin.None,
                    memoizationSession: memoSession, contentSession: contentSession);

                // Populate the map
                var contentHash = ContentHash.Random();
                var strongFingerprint = StrongFingerprint.Random();
                var chlResult = new ContentHashListResult(
                    new ContentHashListWithDeterminism(new ContentHashList(new[] { contentHash }), CacheDeterminism.None),
                    "token", lastContentPinnedTime: null);

                memoDb.AssociatedContentNeedsPinning(operationContext, strongFingerprint, chlResult);

                // Call NotifyContentDeletedAsync through the IContentDeletionNotifier interface
                var notifier = (IContentDeletionNotifier)oneLevelSession;
                await notifier.NotifyContentDeletedAsync(context, contentHash);

                // Verify the full chain executed
                Assert.Contains(strongFingerprint, mockStore.ContentNotFoundNotifications);

                _ = await memoSession.ShutdownAsync(context);
            }
            finally
            {
                _ = await dbMemoStore.ShutdownAsync(context);
            }
        }

        [Fact]
        public async Task ContentNotFoundListenerFiresDeletesFingerprintImmediately()
        {
            // This tests the "content not found" path (Path 1):
            // Content session fires "not found" listener → DatabaseMemoizationSession listener
            // → MetadataStoreMemoizationDatabase.ContentNotFoundOnPlaceAsync → metadata store deletes fingerprint.
            // No retries involved — fingerprint is deleted immediately because the blob is genuinely gone.
            var context = new Context(NullLogger.Instance);
            var operationContext = new OperationContext(context);

            var mockStore = new MockMetadataStoreWithPinNotification();
            var config = new MetadataStoreMemoizationDatabaseConfiguration
            {
                EnableContentRecoveryOnPlaceFailure = true,
            };

            var memoDb = new MetadataStoreMemoizationDatabase(mockStore, config);
            var dbMemoStore = new DatabaseMemoizationStore(memoDb);

            _ = await dbMemoStore.StartupAsync(context);

            try
            {
                // Create a content session that supports listener registration
                var contentSession = new ContentSessionWithNotFoundRegistration();

                // Create DatabaseMemoizationSession with the registrable content session —
                // the constructor registers a listener via AddContentNotFoundOnPlaceListener
                var createResult = dbMemoStore.CreateSession(context, "test", contentSession: contentSession, automaticallyOverwriteContentHashLists: true);
                Assert.True(createResult.Succeeded, $"CreateSession failed: {createResult}");

                var memoSession = createResult.Session!;
                _ = await memoSession.StartupAsync(context);

                // Verify the listener was registered
                Assert.Single(contentSession.Listeners);

                // Populate the content-to-fingerprint map
                var contentHash = ContentHash.Random();
                var strongFingerprint = StrongFingerprint.Random();
                var chlResult = new ContentHashListResult(
                    new ContentHashListWithDeterminism(new ContentHashList(new[] { contentHash }), CacheDeterminism.None),
                    "token", lastContentPinnedTime: null);

                memoDb.AssociatedContentNeedsPinning(operationContext, strongFingerprint, chlResult);

                // Simulate: content session detects "not found" and fires the registered listener
                // (this is what AzureBlobStorageContentSession.PlaceFileCoreAsync does)
                await contentSession.SimulateContentNotFound(context, contentHash);

                // Verify: fingerprint was deleted immediately via the listener chain
                Assert.Contains(strongFingerprint, mockStore.ContentNotFoundNotifications);

                _ = await memoSession.ShutdownAsync(context);
            }
            finally
            {
                _ = await dbMemoStore.ShutdownAsync(context);
            }
        }

        #region Minimal mocks

        /// <summary>
        /// Mock metadata store that tracks fingerprint deletion notifications.
        /// </summary>
        private class MockMetadataStoreWithPinNotification : IMetadataStoreWithContentPinNotification
        {
            public List<StrongFingerprint> ContentNotFoundNotifications { get; } = new();
            public List<StrongFingerprint> PinnedFingerprints { get; } = new();

            public string Name => nameof(MockMetadataStoreWithPinNotification);

            public bool StartupCompleted => true;
            public bool StartupStarted => true;
            public bool ShutdownCompleted => false;
            public bool ShutdownStarted => false;

            public Task<BoolResult> StartupAsync(Context context) => Task.FromResult(BoolResult.Success);
            public Task<BoolResult> ShutdownAsync(Context context) => Task.FromResult(BoolResult.Success);

            public Task<Result<bool>> CompareExchangeAsync(OperationContext context, StrongFingerprint strongFingerprint, SerializedMetadataEntry replacement, string expectedReplacementToken)
                => Task.FromResult(Result.Success(true));

            public Task<Result<LevelSelectors>> GetLevelSelectorsAsync(OperationContext context, Fingerprint weakFingerprint, int level)
                => Task.FromResult(Result.Success(new LevelSelectors(new List<Selector>(), false)));

            public Task<Result<SerializedMetadataEntry>> GetContentHashListAsync(OperationContext context, StrongFingerprint strongFingerprint)
                => Task.FromResult(Result.Success(new SerializedMetadataEntry()));

            public Task<GetStatsResult> GetStatsAsync(Context context)
                => Task.FromResult(new GetStatsResult(new CounterSet()));

            public Task<Result<bool>> NotifyContentWasPinnedAsync(OperationContext context, StrongFingerprint strongFingerprint)
            {
                PinnedFingerprints.Add(strongFingerprint);
                return Task.FromResult(Result.Success(true));
            }

            public Task<Result<bool>> NotifyAssociatedContentWasNotFoundAsync(OperationContext context, StrongFingerprint strongFingerprint)
            {
                ContentNotFoundNotifications.Add(strongFingerprint);
                return Task.FromResult(Result.Success(true));
            }
        }

        /// <summary>
        /// Minimal IContentSession stub for constructing OneLevelCacheSession.
        /// </summary>
        private class MinimalContentSession : IContentSession
        {
            public string Name => "MinimalContentSession";
            public bool StartupCompleted => true;
            public bool StartupStarted => true;
            public bool ShutdownCompleted => false;
            public bool ShutdownStarted => false;

            public Task<BoolResult> StartupAsync(Context context) => Task.FromResult(BoolResult.Success);
            public Task<BoolResult> ShutdownAsync(Context context) => Task.FromResult(BoolResult.Success);
            public void Dispose() { }

            public Task<PinResult> PinAsync(Context context, ContentHash contentHash, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new System.NotImplementedException();
            public Task<IEnumerable<Task<Indexed<PinResult>>>> PinAsync(Context context, IReadOnlyList<ContentHash> contentHashes, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new System.NotImplementedException();
            public Task<IEnumerable<Task<Indexed<PinResult>>>> PinAsync(Context context, IReadOnlyList<ContentHash> contentHashes, PinOperationConfiguration config) => throw new System.NotImplementedException();
            public Task<OpenStreamResult> OpenStreamAsync(Context context, ContentHash contentHash, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new System.NotImplementedException();
            public Task<PlaceFileResult> PlaceFileAsync(Context context, ContentHash contentHash, ContentStore.Interfaces.FileSystem.AbsolutePath path, FileAccessMode accessMode, FileReplacementMode replacementMode, FileRealizationMode realizationMode, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new System.NotImplementedException();
            public Task<IEnumerable<Task<Indexed<PlaceFileResult>>>> PlaceFileAsync(Context context, IReadOnlyList<ContentHashWithPath> hashesWithPaths, FileAccessMode accessMode, FileReplacementMode replacementMode, FileRealizationMode realizationMode, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new System.NotImplementedException();
            public Task<PutResult> PutFileAsync(Context context, HashType hashType, ContentStore.Interfaces.FileSystem.AbsolutePath path, FileRealizationMode realizationMode, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new System.NotImplementedException();
            public Task<PutResult> PutFileAsync(Context context, ContentHash contentHash, ContentStore.Interfaces.FileSystem.AbsolutePath path, FileRealizationMode realizationMode, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new System.NotImplementedException();
            public Task<PutResult> PutStreamAsync(Context context, HashType hashType, System.IO.Stream stream, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new System.NotImplementedException();
            public Task<PutResult> PutStreamAsync(Context context, ContentHash contentHash, System.IO.Stream stream, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new System.NotImplementedException();
        }

        /// <summary>
        /// Content session that implements IContentNotFoundRegistration, allowing listeners to be registered
        /// and then fired to simulate "content not found" events.
        /// </summary>
        private class ContentSessionWithNotFoundRegistration : IContentSession, IContentNotFoundRegistration
        {
            public List<Func<Context, ContentHash, Task>> Listeners { get; } = new();

            public string Name => "ContentSessionWithNotFoundRegistration";
            public bool StartupCompleted => true;
            public bool StartupStarted => true;
            public bool ShutdownCompleted => false;
            public bool ShutdownStarted => false;

            public void AddContentNotFoundOnPlaceListener(Func<Context, ContentHash, Task> listener)
            {
                Listeners.Add(listener);
            }

            public async Task SimulateContentNotFound(Context context, ContentHash contentHash)
            {
                foreach (var listener in Listeners)
                {
                    await listener(context, contentHash);
                }
            }

            public Task<BoolResult> StartupAsync(Context context) => Task.FromResult(BoolResult.Success);
            public Task<BoolResult> ShutdownAsync(Context context) => Task.FromResult(BoolResult.Success);
            public void Dispose() { }

            public Task<PinResult> PinAsync(Context context, ContentHash contentHash, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new NotImplementedException();
            public Task<IEnumerable<Task<Indexed<PinResult>>>> PinAsync(Context context, IReadOnlyList<ContentHash> contentHashes, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new NotImplementedException();
            public Task<IEnumerable<Task<Indexed<PinResult>>>> PinAsync(Context context, IReadOnlyList<ContentHash> contentHashes, PinOperationConfiguration config) => throw new NotImplementedException();
            public Task<OpenStreamResult> OpenStreamAsync(Context context, ContentHash contentHash, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new NotImplementedException();
            public Task<PlaceFileResult> PlaceFileAsync(Context context, ContentHash contentHash, ContentStore.Interfaces.FileSystem.AbsolutePath path, FileAccessMode accessMode, FileReplacementMode replacementMode, FileRealizationMode realizationMode, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new NotImplementedException();
            public Task<IEnumerable<Task<Indexed<PlaceFileResult>>>> PlaceFileAsync(Context context, IReadOnlyList<ContentHashWithPath> hashesWithPaths, FileAccessMode accessMode, FileReplacementMode replacementMode, FileRealizationMode realizationMode, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new NotImplementedException();
            public Task<PutResult> PutFileAsync(Context context, HashType hashType, ContentStore.Interfaces.FileSystem.AbsolutePath path, FileRealizationMode realizationMode, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new NotImplementedException();
            public Task<PutResult> PutFileAsync(Context context, ContentHash contentHash, ContentStore.Interfaces.FileSystem.AbsolutePath path, FileRealizationMode realizationMode, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new NotImplementedException();
            public Task<PutResult> PutStreamAsync(Context context, HashType hashType, System.IO.Stream stream, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new NotImplementedException();
            public Task<PutResult> PutStreamAsync(Context context, ContentHash contentHash, System.IO.Stream stream, CancellationToken cts, UrgencyHint urgencyHint = UrgencyHint.Nominal) => throw new NotImplementedException();
        }

        #endregion
    }
}
