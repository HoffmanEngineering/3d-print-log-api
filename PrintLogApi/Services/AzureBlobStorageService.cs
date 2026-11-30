using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;

namespace PrintLogApi.Services;

/// <summary>
/// Azure Blob Storage implementation for file uploads.
/// </summary>
public class AzureBlobStorageService : IBlobStorageService
{
    private readonly BlobServiceClient _blobServiceClient;
    private readonly TimeProvider _timeProvider;
    private readonly IBlobContainerProvisioner _containerProvisioner;

    public AzureBlobStorageService(
        IConfiguration configuration,
        TimeProvider timeProvider,
        IBlobContainerProvisioner containerProvisioner)
    {
        var connectionString = configuration["AZURE_STORAGE_CONNECTION_STRING"];
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Azure Storage connection string is required for blob operations.");
        _blobServiceClient = new BlobServiceClient(connectionString);
        _timeProvider = timeProvider;
        _containerProvisioner = containerProvisioner;
    }

    /// <summary>
    /// Uploads a file stream to Azure Blob Storage.
    /// </summary>
    public Task<BlobUploadResult> UploadAsync(string containerName, string blobName, Stream stream)
        => UploadCoreAsync(containerName, blobName, stream, metadata: null);

    /// <summary>Uploads a file stream with blob metadata, overwriting any existing blob.</summary>
    public Task<BlobUploadResult> UploadAsync(
        string containerName, string blobName, Stream stream, IReadOnlyDictionary<string, string> metadata)
        => UploadCoreAsync(containerName, blobName, stream, metadata);

    /// <summary>Every blob in a container, with its metadata; nothing when the container does not exist.</summary>
    public IAsyncEnumerable<StoredBlob> ListBlobsAsync(string containerName, CancellationToken cancellationToken = default)
        => ListCoreAsync(containerName, prefix: null, cancellationToken);

    /// <summary>The blobs whose names start with <paramref name="prefix"/>, filtered by the storage service.</summary>
    public IAsyncEnumerable<StoredBlob> ListBlobsAsync(string containerName, string prefix, CancellationToken cancellationToken = default)
        => ListCoreAsync(containerName, prefix, cancellationToken);

    private async IAsyncEnumerable<StoredBlob> ListCoreAsync(
        string containerName,
        string? prefix,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var containerClient = _blobServiceClient.GetBlobContainerClient(containerName);
        if (!await containerClient.ExistsAsync(cancellationToken))
            yield break;

        await foreach (var item in containerClient.GetBlobsAsync(
            new GetBlobsOptions { Traits = BlobTraits.Metadata, Prefix = prefix }, cancellationToken))
        {
            yield return new StoredBlob(
                item.Name,
                item.Properties.LastModified,
                item.Properties.ContentLength,
                new Dictionary<string, string>(
                    item.Metadata ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase));
        }
    }

    private async Task<BlobUploadResult> UploadCoreAsync(
        string containerName, string blobName, Stream stream, IReadOnlyDictionary<string, string>? metadata)
    {
        var containerClient = _blobServiceClient.GetBlobContainerClient(containerName);
        await _containerProvisioner.EnsureAsync(
            containerName,
            () => containerClient.CreateIfNotExistsAsync(PublicAccessType.None));

        var blobClient = containerClient.GetBlobClient(blobName);

        if (metadata is null)
            await blobClient.UploadAsync(stream, overwrite: true);
        else
            // No access conditions, so this overwrites, as the plain upload does.
            await blobClient.UploadAsync(stream, new BlobUploadOptions { Metadata = metadata.ToDictionary() });

        return new BlobUploadResult
        {
            BlobPath = $"{containerName}/{blobName}",
            BlobUri = blobClient.Uri
        };
    }

    /// <summary>
    /// Generates a time-limited SAS URL that allows a client to PUT a file directly to Azure Blob Storage.
    /// </summary>
    public Task<Uri> GenerateSasUploadUrlAsync(string containerName, string blobName, TimeSpan expiry)
    {
        var containerClient = _blobServiceClient.GetBlobContainerClient(containerName);
        var blobClient = containerClient.GetBlobClient(blobName);

        var sasBuilder = new BlobSasBuilder
        {
            BlobContainerName = containerName,
            BlobName = blobName,
            Resource = "b",
            ExpiresOn = DateTimeOffset.UtcNow.Add(expiry),
        };
        sasBuilder.SetPermissions(BlobSasPermissions.Write | BlobSasPermissions.Create);

        return Task.FromResult(blobClient.GenerateSasUri(sasBuilder));
    }

    /// <summary>
    /// Generates a time-limited SAS URL that allows a client to GET/download a blob.
    /// Includes Content-Disposition and Content-Type headers in the SAS so the browser handles the download correctly.
    /// </summary>
    public Task<Uri> GenerateSasDownloadUrlAsync(
        string containerName,
        string blobName,
        string contentType,
        string originalFileName,
        TimeSpan expiry)
    {
        var containerClient = _blobServiceClient.GetBlobContainerClient(containerName);
        var blobClient = containerClient.GetBlobClient(blobName);

        var sasBuilder = new BlobSasBuilder
        {
            BlobContainerName = containerName,
            BlobName = blobName,
            Resource = "b",
            ExpiresOn = DateTimeOffset.UtcNow.Add(expiry),
            ContentType = contentType,
            ContentDisposition = $"attachment; filename=\"{originalFileName.Replace("\\", "_").Replace("\"", "_")}\"",
        };
        sasBuilder.SetPermissions(BlobSasPermissions.Read);

        return Task.FromResult(blobClient.GenerateSasUri(sasBuilder));
    }

    /// <summary>
    /// Generates a time-limited SAS URL for displaying a blob inline in the browser.
    /// Expiry is bucketed so repeated calls within a window return a byte-identical URL,
    /// which is what lets the browser's image cache hit at all.
    /// </summary>
    public Task<Uri> GenerateSasInlineUrlAsync(
        string containerName, string blobName, string contentType,
        TimeSpan bucketSize, TimeSpan cacheControlMaxAge)
    {
        if (cacheControlMaxAge >= bucketSize)
            throw new ArgumentException(
                "Cache max-age must be shorter than the bucket size, otherwise a cached " +
                "response can outlive the SAS signature that fetched it.",
                nameof(cacheControlMaxAge));

        var containerClient = _blobServiceClient.GetBlobContainerClient(containerName);
        var blobClient = containerClient.GetBlobClient(blobName);

        if (!blobClient.CanGenerateSasUri)
            throw new InvalidOperationException(
                "Blob client cannot generate a SAS URI. Filament images require a " +
                "shared-key connection string.");

        var sasBuilder = new BlobSasBuilder
        {
            BlobContainerName = containerName,
            BlobName = blobName,
            Resource = "b",
            ExpiresOn = CeilingToBucket(_timeProvider.GetUtcNow(), bucketSize) + bucketSize,
            ContentType = contentType,
            ContentDisposition = "inline",
            CacheControl = $"private, max-age={(int)cacheControlMaxAge.TotalSeconds}",
        };
        sasBuilder.SetPermissions(BlobSasPermissions.Read);

        return Task.FromResult(blobClient.GenerateSasUri(sasBuilder));
    }

    /// <summary>
    /// Rounds an instant up to the next multiple of <paramref name="bucketSize"/>, so every
    /// caller inside one bucket signs the same expiry and therefore the same URL.
    ///
    /// <para><b>The resulting signature lives between one and two bucket widths</b>, because
    /// the caller adds a further <c>bucketSize</c> to what this returns. That second term is
    /// not padding: without it a URL signed just before a boundary would expire almost
    /// immediately, which is the failure bucketing exists to prevent. The cost is that a
    /// six-hour bucket can hand out a signature valid for nearly twelve hours, so a leaked
    /// URL stays usable that long without authentication. Shorten the bucket if that window
    /// is ever judged too wide - do not drop the second term.</para>
    /// </summary>
    private static DateTimeOffset CeilingToBucket(DateTimeOffset instant, TimeSpan bucketSize)
    {
        var ticks = bucketSize.Ticks;
        var rounded = (instant.UtcTicks + ticks - 1) / ticks * ticks;
        return new DateTimeOffset(rounded, TimeSpan.Zero);
    }

    /// <summary>
    /// Downloads a blob from Azure Blob Storage. Returns null if the blob does not exist.
    /// </summary>
    public async Task<(Stream stream, string fileName)?> DownloadAsync(string containerName, string blobName)
    {
        var containerClient = _blobServiceClient.GetBlobContainerClient(containerName);
        var blobClient = containerClient.GetBlobClient(blobName);

        if (!await blobClient.ExistsAsync())
            return null;

        var ms = new MemoryStream();
        await blobClient.DownloadToAsync(ms);
        ms.Position = 0;
        return (ms, Path.GetFileName(blobName));
    }

    /// <summary>
    /// Opens a blob for streaming. Forward-only is one GET whose body is the stream; seekable is
    /// the SDK's read stream, which reads the properties first and then fetches ranges on demand.
    /// A missing blob surfaces as a 404 from that first request, which is the existence check.
    /// </summary>
    public async Task<BlobContent?> OpenReadAsync(
        string containerName, string blobName, bool seekable, CancellationToken cancellationToken = default)
    {
        var blobClient = _blobServiceClient.GetBlobContainerClient(containerName).GetBlobClient(blobName);
        try
        {
            if (seekable)
            {
                var stream = await blobClient.OpenReadAsync(
                    new BlobOpenReadOptions(allowModifications: false), cancellationToken);
                return new BlobContent(stream, stream.Length);
            }

            var download = await blobClient.DownloadStreamingAsync(cancellationToken: cancellationToken);
            return new BlobContent(download.Value.Content, download.Value.Details.ContentLength);
        }
        catch (RequestFailedException ex) when (ex.Status == StatusCodes.Status404NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// The blob's length from its properties (one HEAD request), or null if it does not exist.
    /// </summary>
    public async Task<long?> GetBlobLengthAsync(
        string containerName, string blobName, CancellationToken cancellationToken = default)
    {
        var blobClient = _blobServiceClient.GetBlobContainerClient(containerName).GetBlobClient(blobName);
        try
        {
            var properties = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            return properties.Value.ContentLength;
        }
        catch (RequestFailedException ex) when (ex.Status == StatusCodes.Status404NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes a blob from Azure Blob Storage. Does nothing if the blob does not exist.
    /// </summary>
    public async Task DeleteBlobAsync(string containerName, string blobName)
    {
        var containerClient = _blobServiceClient.GetBlobContainerClient(containerName);
        var blobClient = containerClient.GetBlobClient(blobName);
        await blobClient.DeleteIfExistsAsync();
    }
}
