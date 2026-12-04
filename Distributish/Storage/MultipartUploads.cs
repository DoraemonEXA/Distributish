using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

internal sealed record MultipartStep(int? PartNumber = null, long Offset = 0, long Length = 0,
    string? PutUrl = null, string? VerifyUrl = null, bool Done = false);

internal sealed class MultipartUploads(IDbContextFactory<DistributishDbContext> factory,
    ReleaseStorageSettings destinations, UploadOperationLeases leases, UploadMaintenanceService maintenance,
    UploadMaintenanceSignal signal, TimeProvider clock)
{
    internal async Task<MultipartStep> AdvanceAsync(Guid id, string? origin, string? confirmation, CancellationToken ct)
    {
        var key = id.ToString("N");
        await using var lease = await leases.AcquireAsync(key, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var session = await db.UploadSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == key &&
            db.Releases.Any(r => r.Id == s.ReleaseId && !r.IsDiscarded), ct);
        if (session?.MultipartId == null) throw new ManagementNotFoundException("Direct upload session not found.");
        if (session.Status is UploadStatuses.Ready or UploadStatuses.Verifying or UploadStatuses.WaitingRetry)
            return new(Done: true);
        if (session.Status != UploadStatuses.Uploading) throw new ManagementConflictException("The upload is no longer active.");
        using var bucket = await destinations.OpenAsync(session.DestinationId!.Value, ct);
        if (session.ExpiresAtUtcTicks <= clock.GetUtcNow().UtcTicks)
        {
            await RefreshExpiryAsync(db, session, bucket, ct);
            if (session.ExpiresAtUtcTicks <= clock.GetUtcNow().UtcTicks)
                throw new ManagementConflictException("The upload has expired.");
        }

        var objectKey = session.FinalStorageKey!;
        if (origin != null)
            await S3Bucket.CheckBrowserCorsAsync(await bucket.SignReadAsync(objectKey, HttpVerb.GET), origin, ct);

        var writable = db.UploadSessions.Where(s => s.Id == key && s.Status == UploadStatuses.Uploading
            && db.Releases.Any(r => r.Id == s.ReleaseId && r.ActiveUploadSessionId == key && !r.IsDiscarded));
        if (session.MultipartId.Length == 0)
        {
            if (confirmation != null) throw new ManagementConflictException("The object is not complete.");
            // A lost initiate response can leave a handle under this session's unique key.
            await bucket.AbortPartsAsync(objectKey, ct);
            session.MultipartId = await bucket.BeginAsync(objectKey, session.DeclaredSha256, session.FileName, ct);
            if (await writable.ExecuteUpdateAsync(s => s.SetProperty(u => u.MultipartId, session.MultipartId), ct) == 0)
                throw new ManagementConflictException("The upload was cancelled.");
        }

        var head = await bucket.HeadAsync(objectKey, ct, reservedKey: true);
        if (head == null)
        {
            if (session.SealedETag != null || confirmation != null)
                throw new ManagementConflictException("The completed object is unavailable.");
            var parts = await bucket.PartsAsync(objectKey, session.MultipartId, ct);
            await UpdateProgressAsync(db, session, parts, ct);
            var count = Math.Max(1, (int)((session.DeclaredLength + S3Bucket.PartSize - 1) / S3Bucket.PartSize));
            var byNumber = parts.ToDictionary(p => p.PartNumber!.Value);
            for (var number = 1; number <= count; number++)
            {
                long offset = (number - 1) * S3Bucket.PartSize;
                long length = Math.Min(S3Bucket.PartSize, session.DeclaredLength - offset);
                if (!byNumber.TryGetValue(number, out var part) || part.Size != length)
                    return new(number, offset, length, await bucket.SignPartAsync(objectKey, session.MultipartId, number, length));
            }
            await bucket.CompleteAsync(objectKey, session.MultipartId, parts.Where(p => p.PartNumber <= count)
                .OrderBy(p => p.PartNumber).ToList(), ct);
            head = await bucket.HeadAsync(objectKey, ct) ?? throw new IOException("Completed object is unavailable.");
        }

        if (!S3Bucket.Matches(head, session.DeclaredLength, session.DeclaredSha256)
            || session.SealedETag != null && session.SealedETag != head.ETag)
            return await FailChecksumAsync(key, ct);

        if (confirmation != null && session.SealedETag == null)
            throw new ManagementConflictException("Request verification of the sealed object first.");
        var digest = confirmation ?? await bucket.FullChecksumAsync(objectKey, ct);
        if (digest == null)
        {
            if (await writable.ExecuteUpdateAsync(s => s.SetProperty(u => u.SealedETag, head.ETag)
                .SetProperty(u => u.Offset, session.DeclaredLength), ct) == 0)
                throw new ManagementConflictException("The upload was cancelled.");
            return new(VerifyUrl: await bucket.SignReadAsync(objectKey, HttpVerb.GET), Length: session.DeclaredLength);
        }
        if (!string.Equals(digest, session.DeclaredSha256, StringComparison.OrdinalIgnoreCase))
            return await FailChecksumAsync(key, ct);
        if (await writable.ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UploadStatuses.Verifying)
                .SetProperty(u => u.SealedETag, head.ETag).SetProperty(u => u.Offset, session.DeclaredLength)
                .SetProperty(u => u.UpdatedAtUtc, clock.GetUtcNow()), ct) == 0)
            throw new ManagementConflictException("The upload was cancelled.");
        signal.Pulse();
        return new(Done: true);
    }

    private async Task<MultipartStep> FailChecksumAsync(string id, CancellationToken ct)
    {
        await maintenance.MarkFailedAsync(id, "checksumMismatch", "Stored bytes do not match the source file.", ct);
        signal.Pulse();
        throw new ManagementConflictException("Stored bytes do not match the source file.");
    }

    internal static async Task RefreshExpiryAsync(DistributishDbContext db, UploadSession session, S3Bucket bucket, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(session.MultipartId) || session.SealedETag != null || session.Status != UploadStatuses.Uploading) return;
        try
        {
            var parts = await bucket.PartsAsync(session.FinalStorageKey!, session.MultipartId, ct);
            await UpdateProgressAsync(db, session, parts, ct);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "NoSuchUpload")
        {
            // A committed object may already exist after a lost completion response.
        }
    }

    private static async Task UpdateProgressAsync(DistributishDbContext db, UploadSession session, List<PartDetail> parts, CancellationToken ct)
    {
        if (parts.Count == 0) return;
        var offset = Math.Min(parts.Sum(p => p.Size ?? 0), session.DeclaredLength);
        if (offset <= session.Offset) return;
        var written = parts.Max(p => p.LastModified)!.Value.ToUniversalTime();
        var expiry = Math.Max(session.ExpiresAtUtcTicks, (written + UploadManagementService.SessionLifetime).Ticks);
        await db.UploadSessions.Where(s => s.Id == session.Id && s.Status == UploadStatuses.Uploading)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Offset, offset).SetProperty(s => s.ExpiresAtUtcTicks, expiry), ct);
        session.Offset = offset;
        session.ExpiresAtUtcTicks = expiry;
    }
}
