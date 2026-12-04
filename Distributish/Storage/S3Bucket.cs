using System.Net;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Distributish.Storage;

internal sealed partial class S3Bucket : IDisposable
{
    internal const long PartSize = 16L * 1024 * 1024;
    private const string DigestHeader = "x-amz-meta-sha256";
    private readonly AmazonS3Client client;
    private readonly StorageDestination destination;
    private readonly bool https;

    internal S3Bucket(StorageDestination destination, string accessKey, string secretKey)
    {
        this.destination = destination;
        https = new Uri(destination.Endpoint).Scheme == Uri.UriSchemeHttps;
        client = new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), new AmazonS3Config
        {
            ServiceURL = destination.Endpoint,
            AuthenticationRegion = destination.Region,
            ForcePathStyle = destination.PathStyle,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            MaxErrorRetry = 2
        });
    }

    private string Key(string name) => $"distributish/{destination.Id:N}/{name}";

    internal static bool IsFailure(Exception ex, CancellationToken ct) =>
        ex is AmazonClientException or AmazonServiceException or HttpRequestException or IOException or CryptographicException
            || ex is OperationCanceledException && !ct.IsCancellationRequested;

    internal async Task<GetObjectMetadataResponse?> HeadAsync(string name, CancellationToken ct, bool reservedKey = false)
    {
        try { return await client.GetObjectMetadataAsync(destination.Bucket, Key(name), ct); }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        // S3 can return 403 for a missing key when the user cannot list the bucket.
        // Only a reserved, unpublished upload may proceed to write in this case.
        catch (AmazonS3Exception ex) when (reservedKey && ex.StatusCode == HttpStatusCode.Forbidden) { return null; }
    }

    internal static bool Matches(GetObjectMetadataResponse? head, long length, string sha256) =>
        head != null && head.ContentLength == length &&
        string.Equals(head.Metadata[DigestHeader], sha256, StringComparison.OrdinalIgnoreCase);

    internal Task<GetObjectResponse> ReadAsync(string name, ByteRange? range, CancellationToken ct, string? objectETag = null) =>
        client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = destination.Bucket, Key = Key(name), ByteRange = range, EtagToMatch = objectETag
        }, ct);

    internal async Task StoreAsync(string name, string path, long length, string sha256, CancellationToken ct)
    {
        if (length <= PartSize)
        {
            var put = new PutObjectRequest
            {
                BucketName = destination.Bucket, Key = Key(name), FilePath = path,
                UseChunkEncoding = false, DisablePayloadSigning = https
            };
            put.Metadata[DigestHeader] = sha256;
            await client.PutObjectAsync(put, ct);
            return;
        }

        // A process can exit after S3 assigns an upload ID but before the app sees it.
        // The session has already committed this unique key, so cleanup also covers that window.
        await AbortPartsAsync(name, ct);
        var start = new InitiateMultipartUploadRequest { BucketName = destination.Bucket, Key = Key(name) };
        start.Metadata[DigestHeader] = sha256;
        var upload = await client.InitiateMultipartUploadAsync(start, ct);
        var parts = new List<PartETag>();
        for (long offset = 0; offset < length; offset += PartSize)
        {
            var number = parts.Count + 1;
            var part = await client.UploadPartAsync(new UploadPartRequest
            {
                BucketName = destination.Bucket, Key = Key(name), UploadId = upload.UploadId,
                FilePath = path, FilePosition = offset, PartSize = Math.Min(PartSize, length - offset),
                PartNumber = number, UseChunkEncoding = false, DisablePayloadSigning = https
            }, ct);
            parts.Add(new PartETag(number, part.ETag));
        }
        await client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
        {
            BucketName = destination.Bucket, Key = Key(name), UploadId = upload.UploadId, PartETags = parts
        }, ct);
    }

    internal async Task AbortPartsAsync(string name, CancellationToken ct)
    {
        var key = Key(name);
        var request = new ListMultipartUploadsRequest { BucketName = destination.Bucket, Prefix = key };
        ListMultipartUploadsResponse page;
        do
        {
            page = await client.ListMultipartUploadsAsync(request, ct);
            foreach (var pending in page.MultipartUploads ?? [])
            {
                if (pending.Key != key) continue;
                try { await client.AbortMultipartUploadAsync(destination.Bucket, key, pending.UploadId, ct); }
                catch (AmazonS3Exception ex) when (ex.ErrorCode == "NoSuchUpload") { }
            }
            request.KeyMarker = page.NextKeyMarker;
            request.UploadIdMarker = page.NextUploadIdMarker;
        } while (page.IsTruncated == true);
    }

    internal Task DeleteAsync(string name, CancellationToken ct) => client.DeleteObjectAsync(destination.Bucket, Key(name), ct);

    internal async Task ProbeAsync(CancellationToken ct)
    {
        var name = $"probe-{Guid.NewGuid():N}";
        var bytes = RandomNumberGenerator.GetBytes(32);
        var step = "write";
        var verified = false;
        try
        {
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            var request = new PutObjectRequest
            {
                BucketName = destination.Bucket, Key = Key(name), InputStream = new MemoryStream(bytes),
                UseChunkEncoding = false, DisablePayloadSigning = https
            };
            request.Metadata[DigestHeader] = digest;
            await client.PutObjectAsync(request, ct);
            step = "read";
            if (!Matches(await HeadAsync(name, ct), bytes.Length, digest)) throw new IOException();
            using var read = await ReadAsync(name, null, ct);
            var actual = new byte[bytes.Length];
            await read.ResponseStream.ReadExactlyAsync(actual, ct);
            if (!actual.AsSpan().SequenceEqual(bytes)) throw new IOException();
            step = "multipart";
            await AbortPartsAsync(name, ct);
            (destination.DirectUploads, destination.DirectDownloads) = await ProbeDirectAsync(name, bytes, digest, ct);
            verified = true;
        }
        catch (Exception ex) when (IsFailure(ex, ct)) { throw new StorageSettingsException(step); }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await DeleteAsync(name, cleanup.Token);
            }
            catch (Exception ex) when (IsFailure(ex, CancellationToken.None))
            {
                if (verified) throw new StorageSettingsException("delete");
            }
        }
    }

    public void Dispose() => client.Dispose();
}
