// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BuildXL.Cache.ContentStore.Hashing;
using BuildXL.Cache.ContentStore.Interfaces.Sessions;
using BuildXL.Cache.Interfaces;
using BuildXL.Engine.Cache.Artifacts;
using BuildXL.Engine.Cache.Plugin.CacheCore;
using BuildXL.Native.IO;
using BuildXL.Storage;
using BuildXL.Utilities;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Core.Tasks;
using Xunit;
using FileRealizationMode = BuildXL.Engine.Cache.Artifacts.FileRealizationMode;

namespace Test.BuildXL.Engine.Cache.Plugin.CacheCore
{
    /// <summary>
    /// Verifies that <see cref="CacheCoreArtifactContentCache.TryMaterializeAsync"/> asks the cache to delete content
    /// only after all placement retries fail with corrupt or missing content.
    /// </summary>
    public sealed class CacheCoreContentRecoveryTests
    {
        public enum PlaceOutcome
        {
            Success,
            HashMismatch,
            NotFound,
            OtherFailure,
        }

        [Theory]
        [InlineData(PlaceOutcome.Success, false)]
        [InlineData(PlaceOutcome.HashMismatch, true)]
        [InlineData(PlaceOutcome.NotFound, true)]
        [InlineData(PlaceOutcome.OtherFailure, false)]
        public async Task MaterializationFailureTriggersContentDeletionOnlyForCorruptOrMissingContent(PlaceOutcome outcome, bool expectDelete)
        {
            var context = BuildXLContext.CreateInstanceForTesting();
            var contentHash = ContentHashingUtilities.CreateRandom();
            var session = new PlaceFailingCacheSession(outcome);
            var contentCache = new CacheCoreArtifactContentCache(session, rootTranslator: null);
            string targetPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

            Possible<Unit, Failure> result = await contentCache.TryMaterializeAsync(
                FileRealizationMode.Copy,
                AbsolutePath.Create(context.PathTable, targetPath).Expand(context.PathTable),
                contentHash,
                CancellationToken.None);

            Assert.Equal(outcome == PlaceOutcome.Success, result.Succeeded);
            if (expectDelete)
            {
                // Deletion happens once, after all placement retries are exhausted, and does not mask the original failure.
                Assert.Equal(Helpers.DefaultNumberOfAttempts, session.PlaceAttempts);
                Assert.Equal(new[] { new CasHash(new Hash(contentHash)) }, session.DeletedHashes);
                Assert.Equal(outcome == PlaceOutcome.HashMismatch, result.Failure is ContentHashMismatchFailure);
                Assert.Equal(outcome == PlaceOutcome.NotFound, result.Failure is NoCasEntryFailure);
            }
            else
            {
                Assert.Empty(session.DeletedHashes);
            }
        }

        /// <summary>
        /// <see cref="ICacheSession"/> whose placement returns a fixed outcome and which records content deletions.
        /// </summary>
        private sealed class PlaceFailingCacheSession : ICacheSession
        {
            private readonly PlaceOutcome m_outcome;

            public PlaceFailingCacheSession(PlaceOutcome outcome)
            {
                m_outcome = outcome;
            }

            public int PlaceAttempts { get; private set; }

            public List<CasHash> DeletedHashes { get; } = new List<CasHash>();

            public CacheId CacheId { get; } = new CacheId("PlaceFailingCacheSession");

            public string CacheSessionId => null;

            public bool IsClosed => false;

            public bool StrictMetadataCasCoupling => false;

            public Task<Possible<string, Failure>> ProduceFileAsync(CasHash hash, string filename, FileState fileState, OperationHints hints = default, Guid activityId = default, CancellationToken cancellationToken = default)
            {
                PlaceAttempts++;
                Possible<string, Failure> result = m_outcome switch
                {
                    PlaceOutcome.Success => filename,
                    PlaceOutcome.HashMismatch => new ContentHashMismatchFailure(CacheId.ToString(), hash),
                    PlaceOutcome.NotFound => new NoCasEntryFailure(CacheId.ToString(), hash),
                    _ => new Failure<string>("Simulated unrelated placement failure"),
                };

                return Task.FromResult(result);
            }

            public Task<Possible<ContentDeleteStatus, Failure>> DeleteContentAsync(CasHash hash, CancellationToken cancellationToken = default, Guid activityId = default)
            {
                DeletedHashes.Add(hash);
                return Task.FromResult(new Possible<ContentDeleteStatus, Failure>(ContentDeleteStatus.Deleted));
            }

            public Task<Possible<string, Failure>> CloseAsync(Guid activityId = default) => throw new NotImplementedException();

            public IEnumerable<Task<Possible<StrongFingerprint, Failure>>> EnumerateStrongFingerprints(WeakFingerprintHash weak, OperationHints hints = default, Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<CasEntries, Failure>> GetCacheEntryAsync(StrongFingerprint strong, OperationHints hints = default, Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<string, Failure>> PinToCasAsync(CasHash hash, CancellationToken cancellationToken, OperationHints hints = default, Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<string, Failure>[]> PinToCasAsync(CasEntries hashes, CancellationToken cancellationToken, OperationHints hints = default, Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<StreamWithLength, Failure>> GetStreamAsync(CasHash hash, OperationHints hints = default, Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<CacheSessionStatistics[], Failure>> GetStatisticsAsync(Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<ValidateContentStatus, Failure>> ValidateContentAsync(CasHash hash, UrgencyHint urgencyHint = UrgencyHint.Nominal, Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<CasHash, Failure>> AddToCasAsync(string filename, FileState fileState, CasHash? hash = null, UrgencyHint urgencyHint = UrgencyHint.Nominal, Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<CasHash, Failure>> AddToCasAsync(Stream filestream, CasHash? hash = null, UrgencyHint urgencyHint = UrgencyHint.Nominal, Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<FullCacheRecordWithDeterminism, Failure>> AddOrGetAsync(WeakFingerprintHash weak, CasHash casElement, Hash hashElement, CasEntries hashes, UrgencyHint urgencyHint = UrgencyHint.Nominal, Guid activityId = default) => throw new NotImplementedException();

            public Task<Possible<int, Failure>> IncorporateRecordsAsync(IEnumerable<Task<StrongFingerprint>> strongFingerprints, Guid activityId = default) => throw new NotImplementedException();

            public IEnumerable<Task<StrongFingerprint>> EnumerateSessionFingerprints(Guid activityId = default) => throw new NotImplementedException();
        }
    }
}
