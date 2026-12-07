using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Net.Http.Headers;

namespace Distributish.Storage;

internal sealed class BucketCorsException(string origin, string method, string authority, int status)
    : Exception($"The {method} CORS check at {authority} failed (HTTP {status}). Allow GET and PUT from {origin} in the bucket CORS rules.")
{
    internal string Origin => origin;
    internal string Method => method;
    internal string Authority => authority;
    internal int Status => status;
}

internal sealed partial class S3Bucket
{
    private static readonly HttpClient ProbeClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(15) };

    internal bool DirectDownloadsEnabled => destination.DirectDownloads != false;

    private GetPreSignedUrlRequest SignRequest(string key, HttpVerb verb) => new()
    {
        BucketName = destination.Bucket, Key = Key(key), Verb = verb,
        Protocol = https ? Protocol.HTTPS : Protocol.HTTP, Expires = DateTime.UtcNow.AddMinutes(5)
    };

    internal Task<string> SignReadAsync(string key, HttpVerb verb, string? filename = null)
    {
        var request = SignRequest(key, verb);
        if (filename != null)
        {
            request.ResponseHeaderOverrides.ContentDisposition = AttachmentName(filename);
            request.ResponseHeaderOverrides.ContentType = "application/octet-stream";
        }
        return client.GetPreSignedURLAsync(request);
    }

    private static string AttachmentName(string filename)
    {
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(filename);
        return disposition.ToString();
    }

    internal Task<string> SignPartAsync(string key, string uploadId, int part, long length)
    {
        var request = SignRequest(key, HttpVerb.PUT);
        request.UploadId = uploadId;
        request.PartNumber = part;
        request.Headers.ContentLength = length;
        return client.GetPreSignedURLAsync(request);
    }

    internal async Task<string> BeginAsync(string key, string digest, string fileName, CancellationToken ct)
    {
        var request = new InitiateMultipartUploadRequest { BucketName = destination.Bucket, Key = Key(key) };
        request.Headers.ContentDisposition = AttachmentName(fileName);
        request.ContentType = "application/octet-stream";
        request.Metadata[DigestHeader] = digest;
        return (await client.InitiateMultipartUploadAsync(request, ct)).UploadId;
    }

    internal async Task<List<PartDetail>> PartsAsync(string key, string uploadId, CancellationToken ct)
    {
        var request = new ListPartsRequest { BucketName = destination.Bucket, Key = Key(key), UploadId = uploadId };
        var parts = new List<PartDetail>();
        ListPartsResponse page;
        do
        {
            page = await client.ListPartsAsync(request, ct);
            parts.AddRange(page.Parts ?? []);
            request.PartNumberMarker = page.NextPartNumberMarker?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        } while (page.IsTruncated == true);
        return parts;
    }

    internal Task CompleteAsync(string key, string uploadId, List<PartDetail> parts, CancellationToken ct) =>
        client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
        {
            BucketName = destination.Bucket, Key = Key(key), UploadId = uploadId,
            PartETags = parts.Select(p => new PartETag(p.PartNumber!.Value, p.ETag)).ToList()
        }, ct);

    internal async Task<string?> FullChecksumAsync(string key, CancellationToken ct)
    {
        try
        {
            var head = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = destination.Bucket, Key = Key(key), ChecksumMode = ChecksumMode.ENABLED
            }, ct);
            if (head.ChecksumType == ChecksumType.FULL_OBJECT && !string.IsNullOrEmpty(head.ChecksumSHA256))
                return Convert.ToHexString(Convert.FromBase64String(head.ChecksumSHA256));
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented or HttpStatusCode.Forbidden)
        {
            // The regular metadata request already succeeded. Use publisher verification.
        }
        return null;
    }

    internal static async Task CheckBrowserCorsAsync(string url, string origin, CancellationToken ct)
    {
        foreach (var method in new[] { "GET", "PUT" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, url);
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", method);
            using var response = await ProbeClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode || !response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins)
                || !origins.Any(o => o == "*" || o == origin)
                || !response.Headers.TryGetValues("Access-Control-Allow-Methods", out var allowed)
                || !allowed.SelectMany(v => v.Split(',')).Any(v => v.Trim() == "*" || v.Trim() == method))
                throw new BucketCorsException(origin, method, new Uri(url).Authority, (int)response.StatusCode);
        }
    }

    internal async Task ProbeBrowserCorsAsync(string origin, CancellationToken ct) =>
        await CheckBrowserCorsAsync(await SignReadAsync($"cors-probe-{Guid.NewGuid():N}", HttpVerb.GET), origin, ct);

    internal async Task<(bool Upload, bool Download)> ProbeDirectAsync(string key, byte[] bytes, string digest, CancellationToken ct)
    {
        var download = false;
        try
        {
            var url = await SignReadAsync(key, HttpVerb.GET, "probe.bin");
            using var read = await ProbeClient.GetAsync(url, ct);
            download = read.IsSuccessStatusCode && (await read.Content.ReadAsByteArrayAsync(ct)).SequenceEqual(bytes);
        }
        catch (Exception ex) when (IsFailure(ex, ct)) { }
        var upload = false;
        var partKey = key + "-parts";
        try
        {
            var id = await BeginAsync(partKey, digest, "probe.bin", ct);
            var url = await SignPartAsync(partKey, id, 1, bytes.Length);
            using var payload = new ByteArrayContent(bytes);
            using var put = await ProbeClient.PutAsync(url, payload, ct);
            put.EnsureSuccessStatusCode();
            var parts = await PartsAsync(partKey, id, ct);
            await CompleteAsync(partKey, id, parts, ct);
            using var verified = await ProbeClient.GetAsync(await SignReadAsync(partKey, HttpVerb.GET), ct);
            upload = verified.IsSuccessStatusCode && (await verified.Content.ReadAsByteArrayAsync(ct)).SequenceEqual(bytes);
        }
        catch (Exception ex) when (IsFailure(ex, ct)) { }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await AbortPartsAsync(partKey, cleanup.Token);
            await DeleteAsync(partKey, cleanup.Token);
        }
        return (upload, download);
    }
}
