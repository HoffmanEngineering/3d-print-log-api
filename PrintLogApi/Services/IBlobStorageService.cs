namespace PrintLogApi.Services;

/// <summary>
/// Result of a blob upload operation.
/// </summary>
public class BlobUploadResult
{
    /// <summary>
    /// The blob path relative to storage (e.g., "container/filename.jpg")
    /// </summary>
    /// <remarks>
    /// Null-forgiven rather than nullable: this type is never deserialized, and its single
    /// construction site (AzureBlobStorageService.UploadAsync) always assigns both properties.
    /// </remarks>
    public string BlobPath { get; set; } = null!;

    /// <summary>
    /// The public URI/URL of the blob for accessing it.
    /// </summary>
    public Uri BlobUri { get; set; } = null!;
}

/// <summary>A blob opened for reading, and its full length in bytes.</summary>
/// <remarks>The caller owns <see cref="Content"/> and must dispose it.</remarks>
public sealed record BlobContent(Stream Content, long Length);

/// <summary>One blob in a container listing, with its metadata.</summary>
public sealed record StoredBlob(
    string Name, DateTimeOffset? LastModified, long? Length, IReadOnlyDictionary<string, string> Metadata);

/// <summary>
/// Service for managing blob storage operations (file uploads).
/// </summary>
public interface IBlobStorageService
{
    /// <summary>
    /// Uploads a file stream to blob storage.
    /// </summary>
    /// <param name="containerName">The blob container name</param>
    /// <param name="blobName">The name/path of the blob file</param>
    /// <param name="stream">The file stream to upload</param>
    /// <returns>Upload result containing blob path and URI</returns>
    Task<BlobUploadResult> UploadAsync(string containerName, string blobName, Stream stream);

    /// <summary>
    /// Uploads a file stream with blob metadata (names must be valid C# identifiers, values
    /// ASCII). Overwrites an existing blob, metadata included.
    /// </summary>
    Task<BlobUploadResult> UploadAsync(
        string containerName, string blobName, Stream stream, IReadOnlyDictionary<string, string> metadata);

    /// <summary>
    /// Every blob in a container, with its metadata; nothing when the container does not exist.
    /// For tools (the image backfill's transparency repair). No request path lists a container.
    /// </summary>
    IAsyncEnumerable<StoredBlob> ListBlobsAsync(string containerName, CancellationToken cancellationToken = default);

    /// <summary>
    /// The blobs whose names start with <paramref name="prefix"/>. Azure filters on the server; this
    /// default (for test doubles) filters the full listing.
    /// </summary>
    async IAsyncEnumerable<StoredBlob> ListBlobsAsync(
        string containerName,
        string prefix,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var blob in ListBlobsAsync(containerName, cancellationToken))
        {
            if (blob.Name.StartsWith(prefix, StringComparison.Ordinal))
            {
                yield return blob;
            }
        }
    }

    /// <summary>
    /// Generates a time-limited SAS URL that allows a client to PUT a file directly to Azure Blob Storage.
    /// </summary>
    Task<Uri> GenerateSasUploadUrlAsync(string containerName, string blobName, TimeSpan expiry);

    /// <summary>
    /// Generates a time-limited SAS URL that allows a client to GET/download a blob.
    /// Includes Content-Disposition and Content-Type headers in the SAS so the browser handles the download correctly.
    /// </summary>
    Task<Uri> GenerateSasDownloadUrlAsync(
        string containerName,
        string blobName,
        string contentType,
        string originalFileName,
        TimeSpan expiry);

    /// <summary>
    /// Generates a time-limited SAS URL for displaying a blob inline in the browser.
    /// </summary>
    /// <param name="bucketSize">
    /// Expiry is rounded up to a multiple of this, so repeated calls within a window
    /// return a byte-identical URL. Browsers key their image cache on the URL, so an
    /// unstable URL means the cache never hits and SAS buys nothing over proxying.
    /// </param>
    /// <param name="cacheControlMaxAge">
    /// Emitted as Cache-Control. Must be strictly less than <paramref name="bucketSize"/>
    /// so a cached response cannot outlive the signature that fetched it.
    /// </param>
    Task<Uri> GenerateSasInlineUrlAsync(
        string containerName,
        string blobName,
        string contentType,
        TimeSpan bucketSize,
        TimeSpan cacheControlMaxAge);

    /// <summary>
    /// Downloads a blob and returns its content as a stream.
    /// Returns null if the blob does not exist.
    /// </summary>
    Task<(Stream stream, string fileName)?> DownloadAsync(string containerName, string blobName);

    /// <summary>
    /// Opens a blob for streaming to a response, without buffering it and without a separate
    /// existence check. Returns null if the blob does not exist.
    /// </summary>
    /// <param name="seekable">
    /// True when the caller needs to seek (a range request). That costs a properties read
    /// before the first byte; otherwise the stream is a single forward-only download.
    /// </param>
    Task<BlobContent?> OpenReadAsync(
        string containerName, string blobName, bool seekable, CancellationToken cancellationToken = default);

    /// <summary>
    /// The blob's length in bytes, read from storage, or null if the blob does not exist. For a
    /// blob a client wrote through a SAS URL, which cannot bound its size, this is the only
    /// trustworthy figure.
    /// </summary>
    Task<long?> GetBlobLengthAsync(string containerName, string blobName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a blob from storage. Does nothing if the blob does not exist.
    /// </summary>
    /// <param name="containerName">The blob container name</param>
    /// <param name="blobName">The name/path of the blob file</param>
    Task DeleteBlobAsync(string containerName, string blobName);
}
