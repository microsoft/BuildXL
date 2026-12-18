// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using BuildXL.Cache.BuildCacheResource.Model;
using BuildXL.Cache.ContentStore.Distributed.Blob;
using BuildXL.Cache.ContentStore.Distributed.Test.Stores;
using BuildXL.Cache.ContentStore.FileSystem;
using BuildXL.Cache.ContentStore.Hashing;
using BuildXL.Cache.ContentStore.Interfaces.Auth;
using BuildXL.Cache.ContentStore.Interfaces.FileSystem;
using BuildXL.Cache.ContentStore.Interfaces.Results;
using BuildXL.Cache.ContentStore.Interfaces.Logging;
using BuildXL.Cache.ContentStore.Interfaces.Sessions;
using BuildXL.Cache.ContentStore.Interfaces.Stores;
using BuildXL.Cache.ContentStore.Interfaces.Time;
using BuildXL.Cache.ContentStore.Tracing;
using BuildXL.Cache.ContentStore.Tracing.Internal;
using BuildXL.Cache.ContentStore.Interfaces.Tracing;
using BuildXL.Cache.ContentStore.InterfacesTest.Results;
using BuildXL.Cache.ContentStore.InterfacesTest.Sessions;
using BuildXL.Cache.ContentStore.Sessions.Internal;
using BuildXL.Cache.ContentStore.Logging;
using BuildXL.Cache.ContentStore.Stores;
using BuildXL.Cache.ContentStore.UtilitiesCore;
using BuildXL.Cache.ContentStore.Utils;
using ContentStoreTest.Distributed.Redis;
using ContentStoreTest.Test;
using FluentAssertions;
using Xunit;

#nullable enable

namespace BuildXL.Cache.ContentStore.Distributed.Test;

[Collection("Redis-based tests")]
[Trait("Category", "WindowsOSOnly")] // 'redis-server' executable no longer exists
public class AzureBlobStorageContentSessionTests : ContentSessionTests
{
    private readonly string _runId = ThreadSafeRandom.LowercaseAlphanumeric(10);
    private readonly LocalRedisFixture _fixture;

    protected virtual BlobCacheVersion CacheVersion => BlobCacheVersion.V0;

    protected virtual bool UseBuildCacheConfiguration => false;

    protected override bool RunEvictionBasedTests { get; } = false;

    protected override bool EnablePinContentSizeAssertions { get; } = false;

    public AzureBlobStorageContentSessionTests(LocalRedisFixture fixture, ITestOutputHelper output)
        : base(() => new PassThroughFileSystem(TestGlobal.Logger), TestGlobal.Logger, canHibernate: false, output)
    {
        _fixture = fixture;
    }

    protected override IContentStore CreateStore(
        DisposableDirectory testDirectory,
        ContentStoreConfiguration configuration)
    {
        // This is done on purpose as we need to properly dispose of the Azure Storage emulator
        throw new NotImplementedException();
    }

    protected override async Task RunReadOnlyTestAsync(ImplicitPin implicitPin, Func<Context, IContentSession, Task> funcAsync)
    {
        using var directory = new DisposableDirectory(FileSystem);

        // ReadOnly/ReadWrite implementation is equivalent for the BlobContentStore
        await RunTestAsync(implicitPin, directory, (context, session) => funcAsync(context, session));
    }

    protected override async Task RunTestAsync(
        ImplicitPin implicitPin,
        DisposableDirectory? directory,
        Func<Context, IContentSession, Task> funcAsync)
    {
        var context = new Context(Logger);

        bool useNewDirectory = directory == null;
        if (useNewDirectory)
        {
            directory = new DisposableDirectory(FileSystem);
        }

        try
        {
            using (var storage = CreateBlobContentStore(out var store))
            {
                try
                {
                    await store.StartupAsync(context).ShouldBeSuccess();

                    var createResult = store.CreateSession(context, Name, implicitPin).ShouldBeSuccess();
                    using (var session = createResult.Session)
                    {
                        try
                        {
                            Assert.False(session!.StartupStarted);
                            Assert.False(session!.StartupCompleted);
                            Assert.False(session!.ShutdownStarted);
                            Assert.False(session!.ShutdownCompleted);

                            await session!.StartupAsync(context).ShouldBeSuccess();

                            await funcAsync(context, session);
                        }
                        finally
                        {
                            await session!.ShutdownAsync(context).ShouldBeSuccess();
                        }

                        Assert.True(session!.StartupStarted);
                        Assert.True(session!.StartupCompleted);
                        Assert.True(session!.ShutdownStarted);
                        Assert.True(session!.ShutdownCompleted);
                    }
                }
                finally
                {
                    await store.ShutdownAsync(context).ShouldBeSuccess();
                }
            }
        }
        finally
        {
            if (useNewDirectory)
            {
                directory!.Dispose();
            }
        }
    }

    [Fact]
    public Task BulkPinManyFiles()
    {
        // This is testing that the store is not sending too many bulk subrequests within a single API call. Mainly
        // important when using the bulk pin strategies
        return RunTestAsync(
            ImplicitPin.None,
            null,
            async (context, session) =>
            {
                var fileCount = 1337;
                var randomHashes = Enumerable.Range(0, fileCount).Select(i => ContentHash.Random()).ToList();
                var results = (await session.PinAsync(context, randomHashes, Token)).ToList();
                Assert.Equal(fileCount, results.Count);
                foreach (var result in results)
                {
                    var pinResult = await result;
                    Assert.Equal(PinResult.ResultCode.ContentNotFound, pinResult.Item.Code);
                }
            });
    }

    [Fact]
    public Task TouchEmptyBlob()
    {
        // By putting an empty file twice, we ensure we're triggering the Touch logic.
        return RunTestAsync(
            ImplicitPin.None,
            null,
            async (context, session) =>
            {
                var stream = new MemoryStream(0);
                await session.PutStreamAsync(context, HashType.Vso0, stream, CancellationToken.None).ShouldBeSuccess();
                await session.PutStreamAsync(context, HashType.Vso0, stream, CancellationToken.None).ShouldBeSuccess();
            });
    }

    [Fact]
    public Task RepeatedBulkPinShouldSucceedAsync()
    {
        return RunTestAsync(
            ImplicitPin.None,
            null,
            async (context, session) =>
            {
                var fileCount = 5;
                var contentHashes = await session.PutRandomAsync(context, ContentHashType, false, fileCount, ContentByteCount, true);

                {
                    var results = (await session.PinAsync(context, contentHashes, Token)).ToList();
                    Assert.Equal(fileCount, results.Count);
                    foreach (var result in results)
                    {
                        var pinResult = await result;
                        pinResult.Item.ShouldBeSuccess();
                    }
                }

                {
                    var result = await session.PinAsync(context, contentHashes[0], Token);
                    result.ShouldBeSuccess();
                }
            });
    }


    [Fact]
    public Task PutBigFileShouldSucceed()
    {
        return RunTestAsync(
            ImplicitPin.None,
            null,
            async (context, session) =>
            {
                var putResult = await session.PutRandomFileAsync(context, FileSystem, HashType.Vso0, provideHash: false, size: "100 MB".ToSize(), default);
                putResult.ShouldBeSuccess();

                using var placeDirectory = new DisposableDirectory(FileSystem);
                var placeResult = await session.PlaceFileAsync(context, putResult.ContentHash, placeDirectory.Path / "bigfile.dat", FileAccessMode.ReadOnly, FileReplacementMode.FailIfExists, FileRealizationMode.Any, Token);
                placeResult.ShouldBeSuccess();
            });
    }

    [Fact]
    public Task PutAndPlaceLotsOfRandomFilesShouldSucceed()
    {
        return RunTestAsync(
            ImplicitPin.None,
            null,
            async (context, session) =>
            {
                const int FileCount = 50;
                var contentHashes = await session.PutRandomAsync(context, ContentHashType, false, FileCount, ContentByteCount, true);

                using var placeDirectory = new DisposableDirectory(FileSystem);
                var hashes = contentHashes.Select(contentHash => new ContentHashWithPath(
                                                      contentHash,
                                                      placeDirectory.Path / contentHash.ToHex())).ToList();
                var results = await Task.WhenAll(await session.PlaceFileAsync(context, hashes, FileAccessMode.ReadOnly, FileReplacementMode.FailIfExists, FileRealizationMode.Any, Token));
                foreach (var result in results)
                {
                    result.Item.Code.Should().Be(PlaceFileResult.ResultCode.PlacedWithCopy);
                    result.Item.ShouldBeSuccess();
                }
            });
    }

    [Fact]
    public Task PutAndOpenStreamLotsOfRandomFilesShouldSucceed()
    {
        // This is just testing that pinning files repeatedly doesn't have any side effects
        return RunTestAsync(
            ImplicitPin.None,
            null,
            async (context, session) =>
            {
                const int FileCount = 50;
                var contentHashes = await session.PutRandomAsync(context, ContentHashType, false, FileCount, ContentByteCount, true);

                using var placeDirectory = new DisposableDirectory(FileSystem);
                var tasks = contentHashes.Select(contentHash => session.OpenStreamAsync(context, contentHash, Token)).ToList();
                foreach (var result in await Task.WhenAll(tasks))
                {
                    result.Code.Should().Be(OpenStreamResult.ResultCode.Success);
                    result.Stream.Should().NotBeNull();
                    result.ShouldBeSuccess();
                    result.Stream!.Dispose();
                }
            });
    }

    [Fact(Skip = "Used for manual testing of whether the bulk pin logic updates the last access time correctly in Storage")]
    public Task PinSpecificFile()
    {
        OverrideFolderName = "pinSpecificFile";
        return RunTestAsync(
            ImplicitPin.None,
            null,
            async (context, session) =>
            {
                var putResult = await session.PutContentAsync(context, $"hello").ThrowIfFailureAsync();
                var pinResult = await session.PinAsync(context, putResult.ContentHash, Token);
                pinResult.ShouldBeSuccess();

                var pinResults = (await session.PinAsync(context, new[] { putResult.ContentHash }, Token)).ToList();
                pinResult = (await pinResults[0]).Item;
                pinResult.ShouldBeSuccess();
            });
    }

    [Fact]
    public async Task PlaceLargeFileAsync()
    {
        // This test downloads a file in parallel, hence why we check
        using (var placeDirectory = new DisposableDirectory(FileSystem))
        {
            var path = placeDirectory.Path / "file.dat";
            await RunTestAsync(
                ImplicitPin.None,
                null,
                async (context, session) =>
                {
                    var putResult = await session.PutRandomAsync(
                        context,
                        ContentHashType,
                        false,
                        "100MB".ToSize(),
                        Token).ShouldBeSuccess();
                    var result = await session.PlaceFileAsync(
                        context,
                        putResult.ContentHash,
                        path,
                        FileAccessMode.ReadOnly,
                        FileReplacementMode.ReplaceExisting,
                        FileRealizationMode.Any,
                        Token).ShouldBeSuccess();

                    Assert.True(result.IsPlaced());

                    using (var fs = FileSystem.OpenForHashing(path))
                    {
                        (await HashInfoLookup.GetContentHasher(ContentHashType).GetContentHashAsync(fs)).Should()
                            .BeEquivalentTo(putResult.ContentHash);
                    }
                });
        }
    }

    [Fact]
    public async Task DoesntDownloadMismatchingHashes()
    {
        // This test downloads a file in parallel, hence why we check
        using var placeDirectory = new DisposableDirectory(FileSystem);
        var path = placeDirectory.Path / "file.dat";
        await RunTestAsync(
            ImplicitPin.None,
            null,
            async (context, sess) =>
            {
                var session = (sess as ITrustedContentSession)!;

                // Generate some content
                var putResult = await session.PutContentAsync(context, "hello").ThrowIfFailureAsync();
                await session.PlaceFileAsync(
                    context,
                    putResult.ContentHash,
                    path,
                    FileAccessMode.ReadOnly,
                    FileReplacementMode.ReplaceExisting,
                    FileRealizationMode.Any,
                    CancellationToken.None).ThrowIfFailureAsync();

                // Perform a trusted put with invalid hash.
                var invalidHash = ContentHash.Random();
                await session.PutTrustedFileAsync(
                    context,
                    new ContentHashWithSize(invalidHash, 5),
                    path,
                    FileRealizationMode.Any,
                    CancellationToken.None,
                    UrgencyHint.Nominal).ThrowIfFailureAsync();

                // Placing the invalid hash should fail.
                var result = await session.PlaceFileAsync(
                    context,
                    invalidHash,
                    path,
                    FileAccessMode.ReadOnly,
                    FileReplacementMode.ReplaceExisting,
                    FileRealizationMode.Any,
                    Token);

                result.Code.Should().Be(PlaceFileResult.ResultCode.NotPlacedContentHashMismatch);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteRemovesCorruptBlobSoContentCanBeReuploaded(bool enableContentRecoveryOnPlaceFailure)
    {
        using var placeDirectory = new DisposableDirectory(FileSystem);
        var corruptPath = placeDirectory.Path / "corrupt.dat";
        var placePath = placeDirectory.Path / "placed.dat";
        var context = new Context(Logger);

        using var storage = CreateBlobContentStore(out var store, enableContentRecoveryOnPlaceFailure);
        await store.StartupAsync(context).ShouldBeSuccess();
        try
        {
            var session = (ITrustedContentSession)store.CreateSession(context, Name, ImplicitPin.None).ShouldBeSuccess().Session!;
            await session.StartupAsync(context).ShouldBeSuccess();
            try
            {
                var goodBytes = ThreadSafeRandom.GetBytes(100);
                var goodHash = HashInfoLookup.GetContentHasher(ContentHashType).GetContentHash(goodBytes);

                // Poison the blob for goodHash with different bytes.
                FileSystem.WriteAllBytes(corruptPath, ThreadSafeRandom.GetBytes(100));
                await session.PutTrustedFileAsync(
                    context,
                    new ContentHashWithSize(goodHash, 100),
                    corruptPath,
                    FileRealizationMode.Any,
                    CancellationToken.None,
                    UrgencyHint.Nominal).ThrowIfFailureAsync();

                var place = await session.PlaceFileAsync(context, goodHash, placePath, FileAccessMode.ReadOnly, FileReplacementMode.ReplaceExisting, FileRealizationMode.Any, Token);
                place.Code.Should().Be(PlaceFileResult.ResultCode.NotPlacedContentHashMismatch);

                var delete = await store.DeleteAsync(context, goodHash, new DeleteContentOptions { DeleteLocalOnly = false });
                if (!enableContentRecoveryOnPlaceFailure)
                {
                    delete.Code.Should().Be(DeleteResult.ResultCode.ContentNotDeleted);
                    place = await session.PlaceFileAsync(context, goodHash, placePath, FileAccessMode.ReadOnly, FileReplacementMode.ReplaceExisting, FileRealizationMode.Any, Token);
                    place.Code.Should().Be(PlaceFileResult.ResultCode.NotPlacedContentHashMismatch);
                    return;
                }

                delete.ShouldBeSuccess();
                delete.Code.Should().Be(DeleteResult.ResultCode.Success);

                place = await session.PlaceFileAsync(context, goodHash, placePath, FileAccessMode.ReadOnly, FileReplacementMode.ReplaceExisting, FileRealizationMode.Any, Token);
                place.Code.Should().Be(PlaceFileResult.ResultCode.NotPlacedContentNotFound);

                delete = await store.DeleteAsync(context, goodHash, new DeleteContentOptions { DeleteLocalOnly = false });
                delete.ShouldBeSuccess();
                delete.Code.Should().Be(DeleteResult.ResultCode.ContentNotFound);

                // A subsequent upload of the correct bytes must not be skipped as already-present.
                using (var stream = new MemoryStream(goodBytes))
                {
                    await session.PutStreamAsync(context, goodHash, stream, Token).ShouldBeSuccess();
                }

                await session.PlaceFileAsync(context, goodHash, placePath, FileAccessMode.ReadOnly, FileReplacementMode.ReplaceExisting, FileRealizationMode.Any, Token).ShouldBeSuccess();
                FileSystem.ReadAllBytes(placePath).Should().Equal(goodBytes);
            }
            finally
            {
                await session.ShutdownAsync(context).ShouldBeSuccess();
            }
        }
        finally
        {
            await store.ShutdownAsync(context).ShouldBeSuccess();
        }
    }

    [Fact]
    public void TimedOutDownloadDoesNotBlockOrOverwriteRetry()
    {
        using var fileSystem = new PassThroughFileSystem();
        using var disposableDirectory = new DisposableDirectory(fileSystem);
        AbsolutePath destinationPath = disposableDirectory.Path / "content";

        using var timedOutDownload = AzureBlobStorageContentSession.OpenFileStreamForDownload(fileSystem, destinationPath);
        timedOutDownload.WriteByte(1);
        timedOutDownload.Flush();

        // Timeout cleanup must be able to unlink the partial destination even while the Azure operation
        // still owns its stream.
        fileSystem.DeleteFile(destinationPath);

        using (var retry = AzureBlobStorageContentSession.OpenFileStreamForDownload(fileSystem, destinationPath))
        {
            retry.WriteByte(2);
        }

        // A late write targets the unlinked file identity, not the retry's file at the same path.
        timedOutDownload.WriteByte(3);
        timedOutDownload.Flush();

        fileSystem.ReadAllBytes(destinationPath).Should().Equal(2);
    }

    /// <summary>
    /// Reproduces the race where a blob disappears (or changes) between the read-only touch and the write touch
    /// performed when a put finds the content already present. The clock is only read between the two touches, so it
    /// is used to inject the change and to move time forward enough to force the write touch.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PutReuploadsWhenBlobDisappearsBetweenSoftAndHardTouch(bool deleteBlob)
    {
        var context = new Context(Logger);
        var operationContext = new OperationContext(context);

        using var storage = CreateBlobContentStore(out var store, out var configuration);
        await store.StartupAsync(context).ShouldBeSuccess();
        try
        {
            var clock = new InterferingClock();
            IContentSession session = new AzureBlobStorageContentSession(
                new AzureBlobStorageContentSession.Configuration(Name, ImplicitPin.None, configuration),
                store,
                clock);
            await session.StartupAsync(context).ShouldBeSuccess();
            try
            {
                var bytes = ThreadSafeRandom.GetBytes(100);
                var put = await session.PutStreamAsync(context, HashType.Vso0, new MemoryStream(bytes), Token);
                put.ShouldBeSuccess();
                put.ContentAlreadyExistsInCache.Should().BeFalse();

                (BlobClient blob, _) = await store.GetBlobClientAsync(operationContext, put.ContentHash);
                var originalETag = (await blob.GetPropertiesAsync()).Value.ETag;

                clock.Interfere = () =>
                {
                    if (deleteBlob)
                    {
                        // E.g., GC deleting the blob after the read-only touch.
                        blob.Delete();
                    }
                    else
                    {
                        // E.g., a concurrent writer touching the blob, which changes its ETag.
                        blob.SetMetadata(new Dictionary<string, string> { ["test"] = Guid.NewGuid().ToString() });
                    }
                };

                put = await session.PutStreamAsync(context, put.ContentHash, new MemoryStream(bytes), Token);
                put.ShouldBeSuccess();
                clock.Interfered.Should().BeTrue("the write touch should have been forced");

                (await blob.ExistsAsync()).Value.Should().BeTrue();
                var properties = (await blob.GetPropertiesAsync()).Value;
                properties.ETag.Should().NotBe(originalETag);
                if (deleteBlob)
                {
                    // The content was uploaded again rather than reported as already present.
                    put.ContentAlreadyExistsInCache.Should().BeFalse();
                }
                else
                {
                    // The ETag conflict is expected and the read-only touch result is used.
                    put.ContentAlreadyExistsInCache.Should().BeTrue();
                }

                using var placeDirectory = new DisposableDirectory(FileSystem);
                var placePath = placeDirectory.Path / "placed.dat";
                await session.PlaceFileAsync(context, put.ContentHash, placePath, FileAccessMode.ReadOnly, FileReplacementMode.ReplaceExisting, FileRealizationMode.Any, Token).ShouldBeSuccess();
                FileSystem.ReadAllBytes(placePath).Should().Equal(bytes);
            }
            finally
            {
                await session.ShutdownAsync(context).ShouldBeSuccess();
            }
        }
        finally
        {
            await store.ShutdownAsync(context).ShouldBeSuccess();
        }
    }

    private sealed class InterferingClock : IClock
    {
        public Action? Interfere { get; set; }

        public bool Interfered { get; private set; }

        public DateTime UtcNow
        {
            get
            {
                var interfere = Interfere;
                if (interfere is null)
                {
                    return DateTime.UtcNow;
                }

                Interfere = null;
                interfere();
                Interfered = true;

                // Far enough past the last access time to force the write touch.
                return DateTime.UtcNow + TimeSpan.FromDays(2);
            }
        }
    }

    internal string? OverrideFolderName { get; set; }

    private IDisposable? CreateBlobContentStore(out AzureBlobStorageContentStore store, bool enableContentRecoveryOnPlaceFailure = false)
    {
        return CreateBlobContentStore(out store, out _, enableContentRecoveryOnPlaceFailure);
    }

    private IDisposable? CreateBlobContentStore(
        out AzureBlobStorageContentStore store,
        out AzureBlobStorageContentStoreConfiguration storeConfiguration,
        bool enableContentRecoveryOnPlaceFailure = false)
    {
        AzuriteStorageProcess? process = null;
        IBlobCacheContainerSecretsProvider secretsProvider;
        BuildCacheConfiguration? buildCacheConfiguration;
        List<BlobCacheStorageAccountName> shards;

        try
        {
            // Set the storageAccount below to a storage endpoint's URI to use a real storage account, authenticate using
            // Entra ID, and emit User-Delegation SAS tokens for all normal operation. This is useful to test the real way
            // in which the system will interact with Azure Storage.
            string? storageAccount = null;
            if (!string.IsNullOrEmpty(storageAccount))
            {
                process = null;

                var accountUri = new Uri(storageAccount);
                var accountName = AzureStorageUtilities.GetAccountName(accountUri);
                shards = new List<BlobCacheStorageAccountName>
            {
                new BlobCacheStorageNonShardingAccountName(accountName)
            };

                buildCacheConfiguration = new BuildCacheConfiguration()
                {
                    Name = "MyCache",
                    RetentionDays = null,
                    Shards = shards.Select(shard => new BuildCacheShard()
                    {
                        StorageUrl = accountUri,
                        Containers = CreateContainersAsync(accountUri).GetAwaiter().GetResult(),
                    }).ToList()
                };

                secretsProvider = new AzureBuildCacheSecretsProvider(buildCacheConfiguration);
            }
            else
            {
                shards = Enumerable.Range(0, 10)
                   .Select(shard => (BlobCacheStorageAccountName)new BlobCacheStorageShardingAccountName("0123456789", shard, "testing")).ToList();

                // Force it to use a non-sharding account
                shards.Add(new BlobCacheStorageNonShardingAccountName("devstoreaccount1"));
                (process, secretsProvider, buildCacheConfiguration) = CreateTestTopology(_fixture, shards, UseBuildCacheConfiguration);

                // Under the build cache scenario, the account names are created using the corresponding URIs directly. So let's keep that in sync and use those
                if (buildCacheConfiguration != null)
                {
                    shards = buildCacheConfiguration.Shards.Select(shard => shard.GetAccountName()).ToList();
                }
            }

            var configuration = new AzureBlobStorageContentStoreConfiguration()
            {
                EnableContentRecoveryOnPlaceFailure = enableContentRecoveryOnPlaceFailure,
                Topology = new ShardedBlobCacheTopology(
                                        new ShardedBlobCacheTopology.Configuration(
                                            BuildCacheConfiguration: buildCacheConfiguration,
                                            new ShardingScheme(ShardingAlgorithm.JumpHash, shards),
                                            SecretsProvider: secretsProvider,
                                            Universe: OverrideFolderName ?? _runId,
                                            Namespace: "default",
                                            BlobRetryPolicy: new ShardedBlobCacheTopology.BlobRetryPolicy())
                                        {
                                        }),
            };

            store = new AzureBlobStorageContentStore(configuration);
            storeConfiguration = configuration;

            return process;
        }
        catch
        {
            if (process is not null)
            {
                process.Dispose();
            }

            throw;
        }
    }

    private async static Task<List<BuildCacheContainer>> CreateContainersAsync(Uri accountUri)
    {
        var credentials = new InteractiveBrowserCredential();
        var client = new BlobServiceClient(accountUri, credentials);
        var startsOn = DateTime.UtcNow - TimeSpan.FromMinutes(5);
        var expiresOn = DateTime.UtcNow + TimeSpan.FromDays(7);

        var userDelegationKey = await client.GetUserDelegationKeyAsync(startsOn: startsOn, expiresOn: expiresOn);

        var contentContainer = await createContainerAsync("content", BuildCacheContainerType.Content);
        var metadataContainer = await createContainerAsync("metadata", BuildCacheContainerType.Metadata);
        var checkpointContainer = await createContainerAsync("checkpoint", BuildCacheContainerType.Checkpoint);

        return new List<BuildCacheContainer>()
                    {
                        contentContainer,
                        metadataContainer,
                        checkpointContainer
                    };

        async Task<BuildCacheContainer> createContainerAsync(string name, BuildCacheContainerType purpose)
        {
            try
            {
                await client.CreateBlobContainerAsync(name, PublicAccessType.None);
            }
            catch
#pragma warning disable ERP022 // Unobserved exception in a generic exception handler
            {
                // Ignore if the container already exists
            }
#pragma warning restore ERP022 // Unobserved exception in a generic exception handler

            var sasBuilder = new BlobSasBuilder(BlobSasPermissions.All, expiresOn)
            {
                StartsOn = startsOn,
                ExpiresOn = expiresOn,
                BlobContainerName = name,
            };

            var sasQueryParameters = sasBuilder.ToSasQueryParameters(userDelegationKey, client.AccountName);

            return new BuildCacheContainer()
            {
                Name = name,
                Type = purpose,
                Signature = sasQueryParameters.ToString(),
            };
        }
    }

    public static (AzuriteStorageProcess Process, IBlobCacheContainerSecretsProvider secretsProvider, BuildCacheConfiguration? buildCacheConfiguration) CreateTestTopology(
        LocalRedisFixture fixture,
        IReadOnlyList<BlobCacheStorageAccountName> accounts,
        bool usePreauthenticatedUris = false)
    {
        var process = AzuriteStorageProcess.CreateAndStart(
            fixture,
            TestGlobal.Logger,
            accounts: accounts.Select(account => account.AccountName).ToList());

        try
        {
            BuildCacheConfiguration? buildCacheConfiguration;
            IBlobCacheContainerSecretsProvider secretsProvider;
            if (usePreauthenticatedUris)
            {
                buildCacheConfiguration = BuildCacheConfigurationSecretGenerator.GenerateConfigurationFrom("MyCache", process, accounts);
                secretsProvider = new AzureBuildCacheSecretsProvider(buildCacheConfiguration);
            }
            else
            {
                buildCacheConfiguration = null;
                secretsProvider = new ConnectionStringSecretsProvider(process, accounts);
            }

            return (process, secretsProvider, buildCacheConfiguration);
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }
}

public class AzureBlobStorageContentSessionLegacySasUriTests : AzureBlobStorageContentSessionTests
{
    protected override bool UseBuildCacheConfiguration => false;

    public AzureBlobStorageContentSessionLegacySasUriTests(LocalRedisFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class AzureBlobStorageContentSessionBuildCacheSasUriTests : AzureBlobStorageContentSessionTests
{
    protected override bool UseBuildCacheConfiguration => true;

    public AzureBlobStorageContentSessionBuildCacheSasUriTests(LocalRedisFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class AzureBlobStorageContentSessionTouchTests
{
    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, false)]
    public async Task FailedHardTouchUsesExistenceCheckResult(bool hardTouchCancelled, bool existenceCheckSucceeds, bool cancelled, bool blobExists)
    {
        using var log = new RollingMemoryLog(Severity.Debug);
        using var logger = new Logger(synchronous: true, log);
        var context = new OperationContext(new Context(logger), new CancellationToken(cancelled));
        var configuration = new AzureBlobStorageContentStoreConfiguration { Topology = null! };
        using var session = new AzureBlobStorageContentSession(
            new AzureBlobStorageContentSession.Configuration("test", ImplicitPin.None, configuration), null!);

        var client = new BlobClient(new Uri("http://127.0.0.1/container/blob"));
        var softResult = CreateSoftTouchResult();
        var probeError = new RequestFailedException(503, "Existence check throttled", "ServerBusy", innerException: null);
        var hardResult = CreateHardTouchFailure(503, "ServerBusy");
        if (hardTouchCancelled)
        {
            var cancelledContext = new OperationContext(new Context(logger), new CancellationToken(true));
            hardResult = await cancelledContext.PerformOperationWithTimeoutAsync(
                new Tracer("Test"), _ => Task.FromResult(CreateSoftTouchResult()), TimeSpan.FromSeconds(10));
            hardResult.IsCancelled.Should().BeTrue();
        }

        var result = await session.SelectTouchResultAsync(
            context, client, softResult, hardResult, async () =>
            {
                if (existenceCheckSucceeds)
                {
                    return Result.Success(blobExists);
                }

                if (!cancelled)
                {
                    return new Result<bool>(probeError);
                }

                var cancelledResult = await context.PerformOperationWithTimeoutAsync(
                    new Tracer("Test"), _ => Task.FromResult(Result.Success(true)), TimeSpan.FromSeconds(10));
                cancelledResult.IsCancelled.Should().BeTrue();
                return cancelledResult;
            });

        if (existenceCheckSucceeds && !blobExists)
        {
            result.Succeeded.Should().BeFalse();
            result.Exception.Should().BeOfType<RequestFailedException>().Which.ErrorCode.Should().Be("BlobNotFound");
        }
        else
        {
            result.Should().BeSameAs(softResult);
            log.RecentEntries(20).Should().Contain(message =>
                message.Contains(",Info]:") &&
                message.Contains($"Hard touch {(hardTouchCancelled ? "cancelled" : "failed")}") &&
                message.Contains($"blob existence check {(cancelled ? "cancelled" : existenceCheckSucceeds ? "confirmed the blob exists" : "failed")}") &&
                message.Contains("Returning the earlier soft-touch result as before") &&
                message.Contains("container/blob") &&
                (cancelled || existenceCheckSucceeds || message.Contains("Existence check throttled")));
        }
    }

    private static Result<(DateTimeOffset, long?, ETag)> CreateSoftTouchResult() =>
        Result.Success<(DateTimeOffset, long?, ETag)>((DateTimeOffset.UtcNow, 100, new ETag("soft")), isNullAllowed: true);

    private static Result<(DateTimeOffset, long?, ETag)> CreateHardTouchFailure(int status, string errorCode) =>
        new(new RequestFailedException(status, errorCode, errorCode, innerException: null));
}
