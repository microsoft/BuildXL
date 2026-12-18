// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using BuildXL.Cache.ContentStore.FileSystem;
using BuildXL.Cache.ContentStore.Hashing;
using BuildXL.Cache.ContentStore.Interfaces.FileSystem;
using BuildXL.Cache.ContentStore.Interfaces.Results;
using BuildXL.Cache.ContentStore.Interfaces.Sessions;
using BuildXL.Cache.ContentStore.Interfaces.Stores;
using BuildXL.Cache.ContentStore.Interfaces.Time;
using BuildXL.Cache.ContentStore.Interfaces.Tracing;
using BuildXL.Cache.ContentStore.Sessions;
using BuildXL.Cache.ContentStore.Sessions.Internal;
using BuildXL.Cache.ContentStore.Synchronization;
using BuildXL.Cache.ContentStore.Tracing;
using BuildXL.Cache.ContentStore.UtilitiesCore;
using BuildXL.Cache.ContentStore.Utils;
using BuildXL.Cache.Host.Configuration;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Core.Tasks;
using BuildXL.Utilities.Core.Tracing;
using Polly;
using Polly.Retry;
using AbsolutePath = BuildXL.Cache.ContentStore.Interfaces.FileSystem.AbsolutePath;
using Context = BuildXL.Cache.ContentStore.Interfaces.Tracing.Context;
using OperationContext = BuildXL.Cache.ContentStore.Tracing.Internal.OperationContext;

#nullable enable

namespace BuildXL.Cache.ContentStore.Distributed.Blob;

/// <summary>
/// A content session implementation backed by Azure Blobs.
/// </summary>
public sealed class AzureBlobStorageContentSession : RecoverableContentSessionBase, ITrustedContentSession, IBlobContentSession
{
    public record Configuration(
        string Name,
        ImplicitPin ImplicitPin,
        AzureBlobStorageContentStoreConfiguration StoreConfiguration)
    {
    }

    /// <inheritdoc />
    protected override Tracer Tracer { get; } = new(nameof(AzureBlobStorageContentSession), logManager: null, displayName: "BlobSession");

    private readonly AzureBlobStorageContentStoreConfiguration _configuration;
    private readonly Configuration _sessionConfiguration;

    private readonly AzureBlobStorageContentStore _store;
    private readonly BlobStorageClientAdapter _clientAdapter;

    private readonly IAbsFileSystem _fileSystem = PassThroughFileSystem.Default;

    private readonly IClock _clock;

    private readonly SemaphoreSlim _sasGenerationMutex = TaskUtilities.CreateMutex();
    private readonly ConcurrentDictionary<AbsoluteContainerPath, BlobSasQueryParameters> _sasTokens = new();
    private int _cannotGenerateSasToken;

    /// <nodoc />
    public AzureBlobStorageContentSession(Configuration sessionConfiguration, AzureBlobStorageContentStore store, IClock? clock = null)
        : base(sessionConfiguration.Name)
    {
        _sessionConfiguration = sessionConfiguration;
        _configuration = _sessionConfiguration.StoreConfiguration;
        _clock = clock ?? SystemClock.Instance;

        _store = store;
        _clientAdapter = new BlobStorageClientAdapter(
            Tracer,
            new BlobFolderStorageConfiguration()
            {
                StorageInteractionTimeout = _configuration.StorageInteractionTimeout,
            });
    }

    #region IContentSession Implementation

    /// <inheritdoc />
    protected override Task<PinResult> PinCoreAsync(
        OperationContext context,
        ContentHash contentHash,
        UrgencyHint urgencyHint,
        Counter retryCounter)
    {
        AbsoluteBlobPath? blobPath = null;
        return context.PerformOperationWithTimeoutAsync(
            Tracer,
            async context =>
            {
                (var client, blobPath) = await GetBlobClientAsync(context, contentHash);
                // Let's make sure that we bump the last access time
                var touchResult = await TouchAsync(context, client);

                if (!touchResult.Succeeded)
                {
                    // In case the touch operation comes back with a blob not found or condition not met (the latter can be the case when
                    // the touch operation is implemeted with http ranges and targets a non-existent blob), this is treated as a content not found
                    if (touchResult.Exception is RequestFailedException requestFailed &&
                        (requestFailed.ErrorCode == BlobErrorCode.BlobNotFound || requestFailed.ErrorCode == BlobErrorCode.ConditionNotMet))
                    {
                        await TryNotify(context, new DeleteEvent(blobPath!.Value, contentHash));

                        return PinResult.ContentNotFound;
                    }

                    return new PinResult(touchResult);
                }

                await TryNotify(context, new TouchEvent(blobPath!.Value, contentHash, touchResult.Value.contentLength ?? -1));

                return new PinResult(
                    code: PinResult.ResultCode.Success,
                    lastAccessTime: touchResult.Value.dateTimeOffset.UtcDateTime,
                    contentSize: touchResult.Value.contentLength ?? -1);
            },
            traceOperationStarted: false,
            extraEndMessage: _ => blobPath is null
                ? $"ContentHash=[{contentHash.ToShortString()}] BlobPath=[UNKNOWN]"
                : $"BlobPath=[{blobPath}]",
            timeout: _configuration.StorageInteractionTimeout);
    }

    private async Task TryNotify(OperationContext context, RemoteContentEvent @event)
    {
        if (_configuration.Announcer is not null)
        {
            await _configuration.Announcer.Notify(context, @event);
        }
    }

    /// <inheritdoc />
    protected override async Task<OpenStreamResult> OpenStreamCoreAsync(
        OperationContext context,
        ContentHash contentHash,
        UrgencyHint urgencyHint,
        Counter retryCounter)
    {
        // OpenStream is kind of problematic, because we have no way to guarantee the information being read matches
        // the hash while we're reading it. Therefore, we are forced to download into a temporary folder before
        // downloading, and then open a stream to the resulting file. This is not ideal, but it's the best we can do.
        //
        // A couple of things make matters worse:
        //
        // 1. We see people opening streams for files upwards of 13GB, so we don't want to dump into a MemoryStream.
        // 2. We can't return a stream from the Storage SDK directly, because most of those implementations aren't very
        //    careful about whether they keep connections open or not, and we can run out of file handles.
        // 3. People often want to seek in the stream, so we can't just return a network-backed stream to a file
        //    being downloaded at the current time.
        var temporaryPath = _fileSystem.GetTempPath() / Guid.NewGuid().ToString();
        var result = await DownloadToFileAsync(context, contentHash, temporaryPath, FileAccessMode.ReadOnly, FileReplacementMode.FailIfExists).ThrowIfFailureAsync();
        switch (result.ResultCode)
        {
            case PlaceFileResult.ResultCode.PlacedWithHardLink:
            case PlaceFileResult.ResultCode.PlacedWithCopy:
            case PlaceFileResult.ResultCode.PlacedWithMove:
                // We don't close this stream on purpose, the caller is expected to do so.
                var fileStream = new FileStream(path: temporaryPath.Path,
                                                FileMode.Open,
                                                FileAccess.Read,
                                                FileShare.Read | FileShare.Delete,
                                                bufferSize: FileSystemConstants.FileIOBufferSize,
                                                options: FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                return new OpenStreamResult(fileStream.WithLength(length: result.FileSize ?? fileStream.Length));
            case PlaceFileResult.ResultCode.NotPlacedContentNotFound:
                return new OpenStreamResult(null);
            default:
                return new OpenStreamResult(OpenStreamResult.ResultCode.Error, errorMessage: "Attempted to download to a random file name but the download failed in a way that's never supposed to happen");
        }
    }

    /// <inheritdoc />
    protected override async Task<PlaceFileResult> PlaceFileCoreAsync(
        OperationContext context,
        ContentHash contentHash,
        AbsolutePath path,
        FileAccessMode accessMode,
        FileReplacementMode replacementMode,
        FileRealizationMode realizationMode,
        UrgencyHint urgencyHint,
        Counter retryCounter)
    {
        var remoteDownloadResult = await DownloadToFileAsync(context, contentHash, path, accessMode, replacementMode).ThrowIfFailureAsync();
        var result = new PlaceFileResult(
            code: remoteDownloadResult.ResultCode,
            fileSize: remoteDownloadResult.FileSize ?? 0,
            source: PlaceFileResult.Source.BackingStore);

        return result;
    }

    internal static FileStream OpenFileStreamForDownload(IAbsFileSystem fileSystem, AbsolutePath path)
    {
        // A timed-out Azure operation may continue using this stream after the caller has returned. Delete
        // sharing lets timeout cleanup unlink the partial file so a retry can safely recreate the same path.
        Stream stream;
        try
        {
            stream = fileSystem.OpenForWrite(
                path,
                expectingLength: null,
                FileMode.Create,
                FileShare.Delete,
                FileOptions.Asynchronous | FileOptions.SequentialScan).Stream;
        }
        catch (DirectoryNotFoundException)
        {
            fileSystem.CreateDirectory(path.Parent!);

            stream = fileSystem.OpenForWrite(
                path,
                expectingLength: null,
                FileMode.Create,
                FileShare.Delete,
                FileOptions.Asynchronous | FileOptions.SequentialScan).Stream;
        }

        return (FileStream)stream;
    }

    private readonly AsyncRetryPolicy _conflictRetryPolicy = Policy
        // This exception will be thrown when:
        // 1. An upload happens in parallel with a download
        // 2. The file already exists, so the upload decides to touch it
        // 3. The download downloads the first block of the file and then the upload touches it.
        // 4. Because the download will fetch subsequent blocks using an If-Match condition with the ETag of the
        //    first block, the download will fail with a PreconditionFailed error.
        // In these cases, we'll just immediately retry the operation, as the touch has already happened.
        .Handle<RequestFailedException>(e => e.Status == (int)HttpStatusCode.PreconditionFailed)
        .WaitAndRetryAsync(
            retryCount: 5,
            sleepDurationProvider: attempt => TimeSpan.FromMilliseconds(Math.Pow(2, attempt)));

    private async Task<Result<RemoteDownloadResult>> DownloadToFileAsync(
        OperationContext context,
        ContentHash contentHash,
        AbsolutePath path,
        FileAccessMode accessMode,
        FileReplacementMode replacementMode)
    {
        (var client, var blobPath) = await GetBlobClientAsync(context, contentHash);

        var result = await context.PerformOperationWithTimeoutAsync(
            Tracer,
            async context =>
            {
                return await _conflictRetryPolicy.ExecuteAsync((pollyContext) =>
                {
                    return TryDownloadToFileAsync(context, contentHash, path, blobPath, client);
                }, context.Token);
            },
            traceOperationStarted: false,
            timeout: _configuration.StorageInteractionTimeout,
            extraEndMessage: r =>
                             {
                                 var baseline =
                                     $"ContentHash=[{contentHash.ToShortString()}] Path=[{path}] AccessMode=[{accessMode}] ReplacementMode=[{replacementMode}] BlobPath=[{blobPath}]";
                                 if (!r.Succeeded)
                                 {
                                     return baseline;
                                 }

                                 var d = r.Value;
                                 return $"{baseline} {r.Value}";
                             });

        if (result.Succeeded)
        {
            return result;
        }

        // If the above failed, then it's likely there's a leftover partial download at the target path. Deleting it preemptively.
        try
        {
            _fileSystem.DeleteFile(path);
        }
        catch (Exception e)
        {
            return new Result<RemoteDownloadResult>(e, $"Failed to delete {path} containing partial download results for content {contentHash}");
        }

        return result;
    }

    private async Task<Result<RemoteDownloadResult>> TryDownloadToFileAsync(OperationContext context, ContentHash contentHash, AbsolutePath path, AbsoluteBlobPath blobPath, BlobClient client)
    {
        var statistics = new DownloadStatistics();
        long fileSize;
        ContentHash observedContentHash;

        var stopwatch = StopwatchSlim.Start();
        try
        {
            stopwatch.ElapsedAndReset();

            using var fileStream = OpenFileStreamForDownload(_fileSystem, path);
            statistics.OpenFileStreamDuration = stopwatch.ElapsedAndReset();

            await using (var hashingStream = HashInfoLookup
                             .GetContentHasher(contentHash.HashType)
                             .CreateWriteHashingStream(
                                 fileStream,
                                 parallelHashingFileSizeBoundary: _configuration.ParallelHashingFileSizeBoundary))
            {
                var blobDownloadToOptions = new BlobDownloadToOptions()
                {
                    TransferOptions = new StorageTransferOptions()
                    {
                        InitialTransferSize = _configuration.InitialTransferSize,
                        MaximumTransferSize = _configuration.MaximumTransferSize,
                        MaximumConcurrency = _configuration.MaximumConcurrency,
                    },
                };

                // The following download is done in parallel onto the hashing stream. The hashing stream will
                // itself run the hashing of the input in parallel as well.
                await client.DownloadToAsync(
                    hashingStream,
                    blobDownloadToOptions,
                    cancellationToken: context.Token);
                context.Token.ThrowIfCancellationRequested();
                statistics.DownloadDuration = stopwatch.ElapsedAndReset();

                observedContentHash = await hashingStream.GetContentHashAsync();
                statistics.HashingDuration = hashingStream.TimeSpentHashing;
            }

            statistics.WriteDuration = fileStream.GetWriteDurationIfAvailable() ?? TimeSpan.MinValue;
            fileSize = fileStream.Length;
        }
        // This exception will be thrown whenever storage tries to do the first operation on the blob, which
        // should be in the DownloadToAsync.
        catch (RequestFailedException e) when (e.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            statistics.DownloadDuration ??= stopwatch.ElapsedAndReset();

            await TryNotify(context, new DeleteEvent(blobPath, contentHash));
            return Result.Success(new RemoteDownloadResult
            {
                ResultCode = PlaceFileResult.ResultCode.NotPlacedContentNotFound,
                FileSize = null,
                DownloadResult = statistics
            });
        }

        if (observedContentHash != contentHash)
        {
            Tracer.Error(context, $"Hash mismatch: expected {contentHash} but downloaded content hashed to {observedContentHash} from {blobPath}.");

            // The file we downloaded on to disk has the wrong content. Delete it so it can't be used incorrectly.
            try
            {
                _fileSystem.DeleteFile(path);
            }
            catch (Exception exception)
            {
                return new Result<RemoteDownloadResult>(exception, $"Failed to delete {path} containing partial download results for content {contentHash}");
            }

            return Result.Success(
                new RemoteDownloadResult()
                {
                    ResultCode = PlaceFileResult.ResultCode.NotPlacedContentHashMismatch,
                    FileSize = fileSize,
                    DownloadResult = statistics,
                });
        }

        await TryNotify(context, new AddEvent(blobPath, contentHash, fileSize));
        return Result.Success(
            new RemoteDownloadResult
            {
                ResultCode = PlaceFileResult.ResultCode.PlacedWithCopy,
                FileSize = fileSize,
                DownloadResult = statistics,
            });
    }

    /// <inheritdoc />
    protected override async Task<PutResult> PutFileCoreAsync(
        OperationContext context,
        HashType hashType,
        AbsolutePath path,
        FileRealizationMode realizationMode,
        UrgencyHint urgencyHint,
        Counter retryCounter)
    {
        using var streamWithLength = _fileSystem.Open(
            path,
            FileAccess.Read,
            FileMode.Open,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        return await PutStreamCoreAsync(context, hashType, streamWithLength.Stream, urgencyHint, retryCounter);
    }

    /// <inheritdoc />
    protected override async Task<PutResult> PutStreamCoreAsync(
        OperationContext context,
        HashType hashType,
        Stream stream,
        UrgencyHint urgencyHint,
        Counter retryCounter)
    {
        // We can't hash while uploading because the name of the blob must be determined before uploading, so we
        // need to hash before.
        var position = stream.Position;
        var streamWithLength = stream.WithLength(stream.Length - position);
        var contentHash = await HashInfoLookup.GetContentHasher(hashType).GetContentHashAsync(streamWithLength);
        stream.Position = position;

        return await UploadFromStreamAsync(
            context,
            contentHash,
            streamWithLength.Stream,
            streamWithLength.Length);
    }

    // TODO: In the ContentHash-based variants of PutFile and PutStream, we can know the name of the file before
    // hashing it. Therefore, we could have a custom Stream implementation that lets us hash the file as we upload it
    // and cancel the upload if the hash doesn't match at the end of the file. In those cases, we could also do a
    // existence check before uploading to avoid that extra API request.

    #endregion

    #region ITrustedContentSession implementation

    public Task<PutResult> PutTrustedFileAsync(
        Context context,
        ContentHashWithSize contentHashWithSize,
        AbsolutePath path,
        FileRealizationMode realizationMode,
        CancellationToken cts,
        UrgencyHint urgencyHint)
    {
        return PerformPutFileOperationAsync(
                context,
                contentHashWithSize.Hash,
                path,
                realizationMode,
                cts,
                async operationContext =>
                {
                    using var streamWithLength = _fileSystem.Open(
                        path,
                        FileAccess.Read,
                        FileMode.Open,
                        FileShare.Read,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (contentHashWithSize.Size != streamWithLength.Length)
                    {
                        Tracer.Warning(context, $"Expected content size to be {contentHashWithSize.Size} as advertised, but found {streamWithLength.Length} instead");
                    }

                    return await UploadFromStreamAsync(operationContext, contentHashWithSize.Hash, streamWithLength.Stream, streamWithLength.Length);
                },
                trusted: true);
    }

    public AbsolutePath? TryGetWorkingDirectory(AbsolutePath? pathHint)
    {
        return null;
    }

    #endregion

    #region IBlobContentSession implementation

    public async ValueTask<Result<Uri>> TryGetContentUriAsync(Context context, ContentHash contentHash)
    {
        if (Volatile.Read(ref _cannotGenerateSasToken) == 1)
        {
            // We failed previously while generating a SAS token, so we don't try again.
            return Result.FromErrorMessage<Uri>("Cannot generate a SAS token. Check the first error for details.");
        }

        var operationContext = new OperationContext(context);
        (var blobClient, var blobPath) = await GetBlobClientAsync(operationContext, contentHash);
        BlobSasQueryParameters sasToken;

        if (IsSasUri(blobClient.Uri))
        {
            // If the blob client already has a SAS token, we can just return the URI.
            return blobClient.Uri;
        }

        // We might already be authenticated with a SAS token. If it's indeed the case, let's reuse that token instead of
        // generating a new one. The current token has potentially more permissions than we need; but we are guaranteed
        // that it has read permission (cache cannot work without 'read' access).
        var possibleSasCredential = await _store.GetBlobContainerPreauthenticatedSasTokenAsync(operationContext, contentHash);
        // We ignore the 'possibleSasCredential.Succeeded == false' case here, because it means that we are not authenticated with a SAS token.
        // There is a corner case where we are SAS authenticated, and still have a failure here; but it should be a very unlikely case.
        // TODO: maybe log a warning once 
        if (possibleSasCredential.Succeeded)
        {
            var sasString = possibleSasCredential.Value.Signature;
            sasString = sasString.TrimStart('?'); // Remove the leading '?' if it exists.
            return new Uri($"{blobClient.Uri}?{sasString}");
        }

        // BlobClient URI does not have a SAS token, and the session is not using a SAS uri for authentication.
        // The only thing left for us to try is to generate a SAS token ourselves.
        // The success here depends on whether we have permissions to generate SAS tokens for the blob.
        // If we don't, we'll have an exception on our hands.
        try
        {
            sasToken = await TryGetSasToken(operationContext, blobClient, blobPath, contentHash);
        }
        catch (RequestFailedException e)
        {
            // Stop future attempts to generate URIs and SAS tokens.
            Interlocked.Exchange(ref _cannotGenerateSasToken, 1);
            return Result.FromException<Uri>(e, "Underlying cache was not SAS authenticated, so token could not be reused. An attempt to generate a token resulted in exception.");
        }

        BlobUriBuilder uriBuilder = new BlobUriBuilder(blobClient.Uri)
        {
            Sas = sasToken
        };

        return uriBuilder.ToUri();
    }

    private static bool IsSasUri(Uri uri)
    {
        if (uri is null)
        {
            return false;
        }

        var blobUriBuilder = new BlobUriBuilder(uri);
        return blobUriBuilder.Sas != null && !string.IsNullOrEmpty(blobUriBuilder.Sas.Signature);
    }

    private async Task<BlobSasQueryParameters> TryGetSasToken(OperationContext operationContext, BlobClient blobClient, AbsoluteBlobPath blobPath, ContentHash contentHash)
    {
        var containerClient = blobClient.GetParentBlobContainerClient();
        var serviceClient = containerClient.GetParentBlobServiceClient();

        // If we already have a token for this service client and it is still valid, return it.
        if (_sasTokens.TryGetValue(blobPath.ContainerPath, out var token)
            && token.ExpiresOn <= DateTimeOffset.UtcNow.AddMinutes(10))
        {
            return token;
        }

        // Either we have not generated a token for this service client yet, or the existing token has expired.
        using var lockReleaser = await _sasGenerationMutex.AcquireAsync(operationContext.Token);
        // Double check if we still need to generate a new token after acquiring the lock.
        if (_sasTokens.TryGetValue(blobPath.ContainerPath, out token) && token.ExpiresOn <= DateTimeOffset.UtcNow.AddMinutes(10))
        {
            return token;
        }

        // There is no guarantee that we authenticated with a shared key credentials. So client.GenerateSasUri() might not work.
        // Also, if it did work, the generated SAS would have too much permissions, so if it's leaked, it would be a security issue.
        // Instead, generate a user delegation SAS token with limited permissions.
        var startsOn = DateTimeOffset.UtcNow;
        var expiresOn = startsOn.AddHours(1);
        var userDelegationKey = await serviceClient.GetUserDelegationKeyAsync(startsOn, expiresOn);

        // Build the SAS token
        var sasBuilder = new BlobSasBuilder
        {
            BlobContainerName = blobClient.BlobContainerName,
            BlobName = blobClient.Name,
            Resource = "b",
            StartsOn = startsOn,
            ExpiresOn = expiresOn
        };

        sasBuilder.SetPermissions(BlobSasPermissions.Read);

        // Generate the SAS token string
        var sasToken = sasBuilder.ToSasQueryParameters(userDelegationKey.Value, serviceClient.AccountName);
        _sasTokens.AddOrUpdate(blobPath.ContainerPath, sasToken, (key, oldValue) => sasToken);
        return sasToken;
    }

    #endregion

    internal Task<PutResult> UploadFromStreamAsync(
        OperationContext context,
        ContentHash contentHash,
        Stream stream,
        long contentSize)
    {
        AbsoluteBlobPath? blobPath = null;
        return context.PerformOperationWithTimeoutAsync(
            Tracer,
            async context =>
            {
                (var client, blobPath) = await GetBlobClientAsync(context, contentHash);
                // TODO: bandwidth-check and retry
                return await PerformUploadFromStreamAsync(context, contentHash, client, blobPath!.Value, stream, contentSize);
            },
            traceOperationStarted: false,
            extraEndMessage: _ => $"ContentHash=[{contentHash.ToShortString()}] Size=[{contentSize}] BlobPath=[{blobPath.ToString() ?? "UNKNOWN"}]",
            timeout: ComputeMaximumUploadTime(context, contentSize));
    }

    private TimeSpan ComputeMaximumUploadTime(OperationContext context, long? contentSize)
    {
        // This implies the size is unknown.
        if (contentSize is null || contentSize <= 0)
        {
            return _configuration.StorageInteractionTimeout;
        }

        // We do a linear search on purpose as most operations will be for small file sizes (i.e., hit the first entry)
        // and the list is expected to be very small.
        foreach (var entry in _configuration.UploadSafeguardTimeouts)
        {
            if (contentSize <= entry.MaximumSizeBytes)
            {
                return entry.Timeout;
            }
        }

        return _configuration.StorageInteractionTimeout;
    }

    private async Task<PutResult> PerformUploadFromStreamAsync(OperationContext context, ContentHash contentHash, BlobClient client, AbsoluteBlobPath blobPath, Stream stream, long contentSize)
    {
        // See: https://docs.microsoft.com/en-us/rest/api/storageservices/blob-service-error-codes
        const int PreconditionFailed = 412;
        const int BlobAlreadyExists = 409;

        var contentAlreadyExistsInCache = false;
        var position = stream.Position;

        // The Storage service can only reply existence after the entire blob has been uploaded. Unfortunately
        // for us, the larger the file is the more likely that it is also unique, so it doesn't make sense for
        // us to pre-check existence _before_ doing the upload.
        //
        // The ONLY exception to this are deterministic large files (i.e., there's a large file that's always
        // the same and always uploaded). For that specific case, it would make sense to perform a parallel
        // existence check while we upload the file, and cancel the upload if the file already exists.
        // TODO: implement this.
        try
        {
            var blobUploadOptions = new BlobUploadOptions()
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = new ETag("*") },
            };

            // Setting transfer options will more likely than not mean that the SDK will enter a code path
            // where uploads can be chunked. The issue is that chunking uploads are much slower for very small
            // files. Therefore, we only set the transfer options if the file is larger than the initial window.
            if (contentSize >= 0 && contentSize > _configuration.InitialTransferSize)
            {
                blobUploadOptions.TransferOptions = new StorageTransferOptions
                {
                    InitialTransferSize = _configuration.InitialTransferSize,
                    MaximumTransferSize = _configuration.MaximumTransferSize,
                    MaximumConcurrency = _configuration.MaximumConcurrency,
                };
            }

            await client.UploadAsync(
                stream,
                blobUploadOptions,
                cancellationToken: context.Token);
        }
        catch (RequestFailedException e) when (e.Status is PreconditionFailed or BlobAlreadyExists)
        {
            contentAlreadyExistsInCache = true;
        }

        if (contentAlreadyExistsInCache)
        {
            // Garbage collection requires that we bump the last access time of blobs when we attempt
            // to add a content hash list and one of its contents already exists. The reason for this is that,
            // if we don't, a race condition exists where GC could attempt to delete the piece of content before
            // it knows that the new CHL exists. By touching the content, the last access time for this blob will
            // now be above the deletion threshold (GC will not delete blobs touched more recently than 24 hours ago)
            // and the race condition is eliminated.
            var touchResult = await TouchAsync(context, client);

            if (!touchResult.Succeeded)
            {
                // There is a possible race condition here:
                // 1. We try to upload the blob, but it already exists, so the upload fails.
                // 2. In between that time and the touch above, the blob is deleted by GC because it's not referenced
                //    by a CHL and the upload time was too long ago.
                // 3. We try to touch the blob, but it doesn't exist, so the touch fails.
                // In this case, because we actually have the content available to us at this time, we can retry the
                // upload. We do this manually and exactly once on purpose to prevent any weirdnesses around this.
                if (IsBlobNotFound(touchResult))
                {
                    stream.Seek(position, SeekOrigin.Begin);
                    return await PerformUploadFromStreamAsync(context, contentHash, client, blobPath, stream, contentSize);
                }

                return new PutResult(touchResult);
            }

            await TryNotify(context, new TouchEvent(blobPath, contentHash, touchResult.Value.contentLength ?? -1));
        }
        else
        {
            await TryNotify(context, new AddEvent(blobPath, contentHash, contentSize));
        }

        return new PutResult(contentHash, contentSize, contentAlreadyExistsInCache);
    }

    private async Task<Result<(DateTimeOffset dateTimeOffset, long? contentLength, ETag ETag)>> TouchAsync(OperationContext context, BlobClient client)
    {
        // There's two kinds of touch: write and read-only. The write touch forces an update of the blob's
        // metadata, which changes the ETag. The read-only touch does a 1 byte download. The write touch is a
        // "forceful" method, which works but interacts with chunked downloads of files in a not-so-nice way.
        //
        // We really want to avoid the write touch because it'll fail any downloads that may be happening in parallel,
        // which is a problem for large files. if we can, so we try to do a read-only touch first. If that tells
        // us that the last access time was too long ago, we'll also perform a write-only touch.
        var softResult = await _clientAdapter.TouchAsync(context, client, hard: false);
        if (_configuration.IsReadOnly || !softResult.Succeeded)
        {
            return softResult;
        }

        var now = _clock.UtcNow;
        var lastAccessTime = softResult.Value.dateTimeOffset.UtcDateTime;
        if (lastAccessTime > now)
        {
            lastAccessTime = now;
        }

        var timeSinceLastAccess = now - lastAccessTime;

        // When we're below the minimum threshold, we explicitly disallow write-touches. This prevents spurious updates
        // from happening.
        if (timeSinceLastAccess < _configuration.AllowHardTouchThreshold)
        {
            return softResult;
        }

        // When we're over the force threshold, we'll force a write-touch. When we're below the threshold, we'll do
        // this probabilistically to prevent too many write-touches from happening. The intention is that the number of
        // these touches will be low, but that they will happen when the blob is accessed for the first time after a
        // while.
        //
        // Because a single touch is enough to force a reset, this should mostly be good enough because it's quite
        // unlikely that a lot of these happen.
        double lastAccessFraction = Math.Min((timeSinceLastAccess - _configuration.AllowHardTouchThreshold).TotalHours / (_configuration.ForceHardTouchThreshold - _configuration.AllowHardTouchThreshold).TotalHours, 1.0);
        if (timeSinceLastAccess < _configuration.ForceHardTouchThreshold && ThreadSafeRandom.ContinuousUniform(0.0, 1.0) > Math.Pow(lastAccessFraction, 2))
        {
            return softResult;
        }

        // We will only perform a hard touch if the file hasn't changed since we last checked. If it did, then the
        // touch will fail. This is a good thing, because it means that we're touching the file at most once.
        var hardTouch = await _clientAdapter.TouchAsync(context, client, hard: true, etag: softResult.Value.ETag);
        return await SelectTouchResultAsync(context, client, softResult, hardTouch, () => BlobExistsAsync(context, client));
    }

    private Task<Result<bool>> BlobExistsAsync(OperationContext context, BlobClient client)
    {
        return context.PerformOperationWithTimeoutAsync(
            Tracer,
            async context => Result.Success((await client.ExistsAsync(context.Token)).Value),
            timeout: _configuration.StorageInteractionTimeout,
            traceOperationStarted: false,
            extraEndMessage: _ => $"Path=[{client.ToDisplayName()}]");
    }

    internal async Task<Result<(DateTimeOffset dateTimeOffset, long? contentLength, ETag ETag)>> SelectTouchResultAsync(
        OperationContext context,
        BlobClient client,
        Result<(DateTimeOffset dateTimeOffset, long? contentLength, ETag ETag)> softResult,
        Result<(DateTimeOffset dateTimeOffset, long? contentLength, ETag ETag)> hardResult,
        Func<Task<Result<bool>>> blobExistsAsync)
    {
        if (hardResult.Succeeded || IsBlobNotFound(hardResult))
        {
            return hardResult;
        }

        // Report BlobNotFound only when absence is confirmed; otherwise, best-effort behavior.
        var exists = await blobExistsAsync();
        if (!exists.Succeeded || exists.Value)
        {
            if (!exists.Succeeded || hardResult.IsCancelled)
            {
                // If verification fails or is cancelled, the blob may have been deleted since the soft touch.
                Tracer.Info(context, $"Hard touch {(hardResult.IsCancelled ? "cancelled" : "failed")}; blob existence check {(exists.IsCancelled ? "cancelled" : exists.Succeeded ? "confirmed the blob exists" : "failed")}. Returning the earlier soft-touch result as before. Path=[{client.ToDisplayName()}] HardTouchError=[{hardResult.ErrorMessage}] ExistenceCheckError=[{exists.ErrorMessage}]");
            }

            return softResult;
        }

        return new Result<(DateTimeOffset dateTimeOffset, long? contentLength, ETag ETag)>(
            new RequestFailedException((int)HttpStatusCode.NotFound, "Blob no longer exists after the read-only touch.", BlobErrorCode.BlobNotFound.ToString(), innerException: null));
    }

    private static bool IsBlobNotFound(ResultBase result) =>
        result.Exception is RequestFailedException requestFailed && requestFailed.ErrorCode == BlobErrorCode.BlobNotFound;

    private Task<(BlobClient Client, AbsoluteBlobPath Path)> GetBlobClientAsync(OperationContext context, ContentHash contentHash)
    {
        return _store.GetBlobClientAsync(context, contentHash);
    }
}

public readonly record struct RemoteDownloadResult
{
    public required PlaceFileResult.ResultCode ResultCode { get; init; }

    public long? FileSize { get; init; }

    public required DownloadStatistics DownloadResult { get; init; }

    /// <inheritdoc />
    public override string ToString()
    {
        return $"{nameof(ResultCode)}=[{ResultCode}] " +
               $"{nameof(FileSize)}=[{FileSize ?? -1}] " +
               $"{DownloadResult.ToString() ?? ""}";
    }
}

public record DownloadStatistics
{
    public TimeSpan? OpenFileStreamDuration { get; set; } = null;

    public TimeSpan? DownloadDuration { get; set; } = null;

    public TimeSpan? WriteDuration { get; set; } = null;

    public TimeSpan? HashingDuration { get; set; } = null;

    /// <inheritdoc />
    public override string ToString()
    {
        return
           $"OpenFileStreamDurationMs=[{OpenFileStreamDuration?.TotalMilliseconds ?? -1}] " +
           $"DownloadDurationMs=[{DownloadDuration?.TotalMilliseconds ?? -1}] " +
           $"WriteDuration=[{WriteDuration?.TotalMilliseconds ?? -1}] " +
           $"HashingDuration=[{HashingDuration?.TotalMilliseconds ?? -1}]"
           ;
    }
}
