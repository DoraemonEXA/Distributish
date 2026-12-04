using Distributish.Storage;

namespace Distributish.Management;

internal static class MultipartEndpoints
{
    internal sealed record Verification(string Sha256);

    internal static void MapMultipartUploads(this RouteGroupBuilder group)
    {
        group.MapPost("/uploads/{id:guid}/multipart/next", (Guid id, bool? checkCors, HttpContext context, MultipartUploads uploads, CancellationToken ct) =>
            uploads.AdvanceAsync(id, checkCors == true ? context.Request.Headers.Origin.FirstOrDefault() : null, null, ct))
            .WithDescription("Returns the next missing presigned PUT, a presigned GET for full-file verification, or done. Retry on the same session after interruption.");
        group.MapPost("/uploads/{id:guid}/multipart/verify", (Guid id, Verification proof, MultipartUploads uploads, CancellationToken ct) =>
        {
            if (proof.Sha256?.Length != 64 || !proof.Sha256.All(Uri.IsHexDigit))
                throw new ManagementValidationException("SHA-256 must contain 64 hexadecimal characters.");
            return uploads.AdvanceAsync(id, null, proof.Sha256, ct);
        });
    }
}
