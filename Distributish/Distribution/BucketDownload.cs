using Amazon.S3;
using ByteRange = Amazon.S3.Model.ByteRange;
using Distributish.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Net.Http.Headers;

namespace Distributish.Distribution;

// Apply the framework's file preconditions and range rules before opening an S3 response body.
internal sealed class BucketDownload(ReleaseArtifact artifact, ReleaseStorageSettings storage, ILogger logger)
    : FileResultExecutorBase(logger), IResult
{
    public async Task ExecuteAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        try
        {
            using var bucket = await storage.OpenAsync(artifact.DestinationId!.Value, ct);
            var info = await bucket.HeadAsync(artifact.StorageKey, ct);
            if (!S3Bucket.Matches(info, artifact.Length, artifact.Sha256))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (context.Request.Query["direct"] == "1" && bucket.DirectDownloadsEnabled)
            {
                var verb = HttpMethods.IsHead(context.Request.Method) ? HttpVerb.HEAD : HttpVerb.GET;
                var url = await bucket.SignReadAsync(artifact.StorageKey, verb, artifact.FileName);
                context.Response.Headers.CacheControl = "private, no-store";
                context.Response.Redirect(url, permanent: false, preserveMethod: true);
                return;
            }
            var action = new ActionContext(context, context.GetRouteData(), new ActionDescriptor());
            var file = new FileContentResult(Array.Empty<byte>(), "application/octet-stream") { FileDownloadName = artifact.FileName };
            var (range, length, serveBody) = SetHeadersAndLog(action, file, artifact.Length, true,
                info!.LastModified, new EntityTagHeaderValue($"\"{artifact.Sha256}\""));
            if (!serveBody) return;

            var bytes = range == null ? null : new ByteRange(range.From!.Value, range.To!.Value);
            using var read = await bucket.ReadAsync(artifact.StorageKey, bytes, ct, info.ETag);
            if (read.ContentLength != (range == null ? artifact.Length : length))
                throw new IOException("Unexpected object response length.");
            await read.ResponseStream.CopyToAsync(context.Response.Body, ct);
        }
        catch (Exception ex) when (S3Bucket.IsFailure(ex, ct) && !context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = ex is AmazonS3Exception { StatusCode: System.Net.HttpStatusCode.NotFound }
                ? StatusCodes.Status404NotFound : StatusCodes.Status503ServiceUnavailable;
        }
    }
}
