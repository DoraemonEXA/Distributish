using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed class UploadMaintenanceService(
    IDbContextFactory<DistributishDbContext> dbFactory,
    IUploadContentStore contentStore,
    DataRootOptions options,
    ReleaseStorageSettings destinations,
    TimeProvider timeProvider,
    UploadOperationLeases operationLeases,
    UploadManagementService uploads,
    ReleaseManifests manifests,
    ArtifactInspectionService inspections,
    ILogger<UploadMaintenanceService> logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public Task RunOnceAsync(CancellationToken cancellationToken = default) =>
        RunCoreAsync(collectOrphans: true, cancellationToken);

    internal async Task<bool> RunCoreAsync(bool collectOrphans, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await RecoverCompletedUploadsAsync(cancellationToken);
            await ExpireSessionsAsync(cancellationToken);
            var deferred = await FinalizePendingAsync(cancellationToken);
            if (collectOrphans)
            {
                await CollectOrphansAsync(cancellationToken);
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                await manifests.MaintainAsync(db, cancellationToken);
            }
            return deferred;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RecoverCompletedUploadsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await db.UploadSessions.AsNoTracking()
            .Where(item => item.Status == UploadStatuses.Uploading && item.MultipartId == null)
            .Select(item => new { item.Id, item.DeclaredLength })
            .ToListAsync(cancellationToken);
        foreach (var candidate in candidates)
        {
            await using var operationLease = operationLeases.TryAcquire(candidate.Id);
            if (operationLease is null)
            {
                continue;
            }
            var offset = await contentStore.GetOffsetAsync(candidate.Id, cancellationToken);
            if (offset is null)
            {
                continue;
            }
            var contentPath = await contentStore.GetContentPathAsync(candidate.Id, cancellationToken);
            var lastWriteTicks = contentPath is not null && File.Exists(contentPath)
                ? new DateTimeOffset(File.GetLastWriteTimeUtc(contentPath), TimeSpan.Zero).UtcTicks
                : 0;
            var now = timeProvider.GetUtcNow();
            var observedExpiry = lastWriteTicks > 0
                ? lastWriteTicks + UploadManagementService.SessionLifetime.Ticks
                : 0;
            await db.UploadSessions
                .Where(item => item.Id == candidate.Id
                    && item.Status == UploadStatuses.Uploading
                    && db.Releases.Any(release => release.Id == item.ReleaseId
                        && !release.IsDiscarded
                        && release.PublishedAtUtc == null
                        && release.ActiveUploadSessionId == item.Id))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Offset, item =>
                        offset.Value > item.Offset ? offset.Value : item.Offset)
                    .SetProperty(item => item.ExpiresAtUtcTicks, item =>
                        offset.Value > item.Offset && observedExpiry > item.ExpiresAtUtcTicks
                            ? observedExpiry
                            : item.ExpiresAtUtcTicks)
                    .SetProperty(item => item.Status, item =>
                        offset.Value == item.DeclaredLength
                            && (offset.Value > item.Offset && observedExpiry > item.ExpiresAtUtcTicks
                                ? observedExpiry
                                : item.ExpiresAtUtcTicks) > now.UtcTicks
                            ? UploadStatuses.Verifying
                            : item.Status)
                    .SetProperty(item => item.UpdatedAtUtc, now),
                    cancellationToken);
        }
    }

    private async Task ExpireSessionsAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var ids = await db.UploadSessions.AsNoTracking()
            .Where(item => (item.Status == UploadStatuses.Uploading
                    || item.Status == UploadStatuses.Verifying
                    || item.Status == UploadStatuses.WaitingRetry)
                && item.ExpiresAtUtcTicks <= now.UtcTicks)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        foreach (var id in ids)
        {
            try { await uploads.ExpireUploadIfNeededAsync(id, cancellationToken); }
            catch (Exception ex) when (S3Bucket.IsFailure(ex, cancellationToken))
            { logger.LogWarning("Could not reconcile expiry for upload {UploadId}. Will retry.", id); }
        }
    }

    private async Task<bool> FinalizePendingAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var ids = await db.UploadSessions.AsNoTracking()
            .Where(item => item.Status == UploadStatuses.Verifying
                    || item.Status == UploadStatuses.WaitingRetry)
            .Where(item => db.Releases.Any(release => release.Id == item.ReleaseId
                && !release.IsDiscarded
                && release.PublishedAtUtc == null
                && release.ActiveUploadSessionId == item.Id))
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        var deferred = false;
        foreach (var id in ids)
        {
            await using var operationLease = operationLeases.TryAcquire(id);
            if (operationLease is null)
            {
                deferred = true;
                continue;
            }
            try
            {
                await FinalizeAsync(id, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException
                or SqliteException
                or DbUpdateException || S3Bucket.IsFailure(exception, cancellationToken))
            {
                logger.LogWarning("Upload {UploadId} will be retried ({ErrorType}).", id, exception.GetType().Name);
                await MarkForRetryAsync(id, new IOException("Storage is unavailable. The upload will be retried."), cancellationToken);
            }
        }
        return deferred;
    }

    private async Task FinalizeAsync(string id, CancellationToken cancellationToken)
    {
        UploadSession session;
        await using (var readDb = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            session = await readDb.UploadSessions.AsNoTracking()
                .SingleAsync(item => item.Id == id, cancellationToken);
        }
        if (timeProvider.GetUtcNow().UtcTicks >= session.ExpiresAtUtcTicks)
        {
            return;
        }

        var storageKey = session.FinalStorageKey;
        if (storageKey is null)
        {
            storageKey = $"{Guid.NewGuid():N}.bin";
            await using var keyDb = await dbFactory.CreateDbContextAsync(cancellationToken);
            var updated = await keyDb.UploadSessions
                .Where(item => item.Id == id
                    && (item.Status == UploadStatuses.Verifying
                        || item.Status == UploadStatuses.WaitingRetry)
                    && item.FinalStorageKey == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.FinalStorageKey, storageKey)
                    .SetProperty(item => item.UpdatedAtUtc, timeProvider.GetUtcNow()),
                    cancellationToken);
            if (updated == 0)
            {
                storageKey = await keyDb.UploadSessions.AsNoTracking()
                    .Where(item => item.Id == id)
                    .Select(item => item.FinalStorageKey)
                    .SingleAsync(cancellationToken);
            }
        }

        using var bucket = session.DestinationId is Guid destinationId
            ? await destinations.OpenAsync(destinationId, cancellationToken) : null;
        var finalPath = options.GetArtifactPath(storageKey!);
        var existingObject = bucket == null ? null : await bucket.HeadAsync(storageKey!, cancellationToken, reservedKey: true);
        if (session.MultipartId != null)
        {
            if (existingObject == null) throw new IOException("Verified object is unavailable.");
            if (session.SealedETag != existingObject.ETag || !S3Bucket.Matches(existingObject, session.DeclaredLength, session.DeclaredSha256))
            {
                await MarkFailedAsync(id, "checksumMismatch", "The verified object has changed.", cancellationToken);
                return;
            }
        }
        else if (bucket == null ? !File.Exists(finalPath) : existingObject == null)
        {
            var contentPath = await contentStore.GetContentPathAsync(id, cancellationToken)
                ?? throw new IOException($"Upload content '{id}' is missing.");
            contentPath = Path.GetFullPath(contentPath);
            var uploadsRoot = Path.GetFullPath(options.UploadsPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!contentPath.StartsWith(uploadsRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"Upload content '{id}' is outside the data root.");
            }
            var result = await HashPayloadAsync(contentPath, cancellationToken);
            if (result.Length != session.DeclaredLength
                || !StringComparer.OrdinalIgnoreCase.Equals(result.Sha256, session.DeclaredSha256))
            {
                await MarkFailedAsync(id, "checksumMismatch", "Received bytes do not match the declared length and SHA-256.", cancellationToken);
                return;
            }
            if (bucket == null)
                File.Move(contentPath, finalPath);
            else
            {
                await bucket.StoreAsync(storageKey!, contentPath, result.Length, result.Sha256, cancellationToken);
                if (!S3Bucket.Matches(await bucket.HeadAsync(storageKey!, cancellationToken), result.Length, result.Sha256))
                    throw new IOException("The stored object's length or digest could not be confirmed.");
            }
        }
        else if (bucket == null)
        {
            var result = await HashFileAsync(finalPath, cancellationToken);
            if (result.Length != session.DeclaredLength
                || !StringComparer.OrdinalIgnoreCase.Equals(result.Sha256, session.DeclaredSha256))
            {
                TryDeleteArtifact(storageKey!);
                await MarkFailedAsync(id, "checksumMismatch", "Received bytes do not match the declared length and SHA-256.", cancellationToken);
                return;
            }
        }
        else if (!S3Bucket.Matches(existingObject, session.DeclaredLength, session.DeclaredSha256))
        {
            await MarkFailedAsync(id, "checksumMismatch", "Stored bytes do not match the verified upload.", cancellationToken);
            return;
        }

        ArtifactInspectionView? inspection = null;
        if (session.PatchSourceVersion is null && ArtifactInspectionService.SupportsFile(session.FileName))
        {
            await using var inspectionDb = await dbFactory.CreateDbContextAsync(cancellationToken);
            var isInstaller = await inspectionDb.Releases.AsNoTracking()
                .Where(item => item.Id == session.ReleaseId)
                .Select(item => item.ResourceVersion == null)
                .SingleAsync(cancellationToken);
            if (isInstaller)
            {
                inspection = await inspections.InspectStoredAsync(
                    session.FileName, session.DeclaredLength, session.DeclaredSha256, session.DestinationId,
                    storageKey!, session.SealedETag ?? existingObject?.ETag, cancellationToken);
            }
        }
        await AttachAsync(id, storageKey!, inspection, cancellationToken);
        await contentStore.DeleteAsync(id, cancellationToken);
        await MarkContentCleanedAsync(id, cancellationToken);
    }

    private async Task AttachAsync(
        string id,
        string storageKey,
        ArtifactInspectionView? inspection,
        CancellationToken cancellationToken,
        bool retryUniqueConflict = true)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = await db.UploadSessions.SingleAsync(item => item.Id == id, cancellationToken);
        if (session.Status == UploadStatuses.Ready)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        if (!UploadStatuses.IsActive(session.Status) || now.UtcTicks >= session.ExpiresAtUtcTicks)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var release = await db.Releases.SingleAsync(item => item.Id == session.ReleaseId, cancellationToken);
        if (release.IsDiscarded
            || release.PublishedAtUtc is not null
            || (release.ResourceVersion ?? release.Build) != session.ReleaseBuild
            || release.ActiveUploadSessionId != id)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var artifact = await db.Artifacts.SingleOrDefaultAsync(
            item => item.SourceUploadSessionId == id,
            cancellationToken);
        if (artifact is null)
        {
            artifact = new ReleaseArtifact
            {
                Id = Guid.NewGuid(),
                ReleaseId = release.Id,
                SourceUploadSessionId = id,
                DestinationId = session.DestinationId,
                StorageKey = storageKey,
                FileName = session.FileName,
                Length = session.DeclaredLength,
                Sha256 = session.DeclaredSha256,
                CreatedAtUtc = now
            };
            db.Artifacts.Add(artifact);
        }
        if (session.PatchSourceVersion is long sourceVersion)
        {
            var patch = await db.ResourcePatches.FindAsync(
                [release.Id, sourceVersion, session.PatchSourceSha256!, session.PatchFormat!], cancellationToken);
            if (patch == null)
            {
                patch = new ResourcePatch { ReleaseId = release.Id, SourceVersion = sourceVersion,
                    SourceSha256 = session.PatchSourceSha256!, Format = session.PatchFormat! };
                db.ResourcePatches.Add(patch);
            }
            patch.ArtifactId = artifact.Id;
        }
        else
        {
            release.CurrentArtifactId = artifact.Id;
            if (inspection is not null)
            {
                inspection = await inspections.ApplySuggestionsAsync(
                    db, release, inspection, preserveConcurrentDisplayVersion: true,
                    session.ReleaseDisplayVersion, cancellationToken);
                artifact.InspectionJson = ArtifactInspectionService.Serialize(inspection);
            }
        }
        release.ActiveUploadSessionId = null;
        release.Revision++;
        release.UpdatedAtUtc = now;
        session.ArtifactId = artifact.Id;
        session.Status = UploadStatuses.Ready;
        session.ErrorCode = null;
        session.ErrorMessage = null;
        session.UpdatedAtUtc = now;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (retryUniqueConflict && IsUniqueConstraint(exception))
        {
            await transaction.RollbackAsync(cancellationToken);
            await AttachAsync(id, storageKey, inspection, cancellationToken, retryUniqueConflict: false);
        }
    }

    private static bool IsUniqueConstraint(Exception exception)
    {
        if (exception is SqliteException { SqliteErrorCode: 19 } sqlite)
            return sqlite.SqliteExtendedErrorCode is 1555 or 2067;
        return exception.InnerException is not null && IsUniqueConstraint(exception.InnerException);
    }

    internal async Task MarkFailedAsync(
        string id,
        string code,
        string message,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = await db.UploadSessions.SingleAsync(item => item.Id == id, cancellationToken);
        if (!UploadStatuses.IsActive(session.Status))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        session.Status = UploadStatuses.Failed;
        session.ErrorCode = code;
        session.ErrorMessage = message;
        session.UpdatedAtUtc = now;
        var release = await db.Releases.SingleAsync(item => item.Id == session.ReleaseId, cancellationToken);
        if (release.PublishedAtUtc is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        if (release.ActiveUploadSessionId == id)
        {
            release.ActiveUploadSessionId = null;
            release.Revision++;
            release.UpdatedAtUtc = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task MarkForRetryAsync(string id, Exception exception, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.UploadSessions
            .Where(item => item.Id == id
                && (item.Status == UploadStatuses.Verifying
                    || item.Status == UploadStatuses.WaitingRetry))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, UploadStatuses.WaitingRetry)
                .SetProperty(item => item.ErrorCode, "storageUnavailable")
                .SetProperty(item => item.ErrorMessage, exception.Message)
                .SetProperty(item => item.RetryCount, item => item.RetryCount + 1)
                .SetProperty(item => item.UpdatedAtUtc, timeProvider.GetUtcNow()),
                cancellationToken);
    }

    private async Task CollectOrphansAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow().UtcTicks;
        await db.ReleaseHistory.Where(entry => entry.ExpiresUtcTicks <= now).ExecuteDeleteAsync(cancellationToken);
        var retired = db.Releases.Where(release => release.IsDiscarded && release.PublishedAtUtc != null
            && !db.ReleaseHistory.Any(entry => entry.ReleaseId == release.Id && entry.Status == ReleaseHistoryStatus.Invalid));
        var retiredIds = await retired.Select(release => release.Id).ToListAsync(cancellationToken);
        foreach (var releaseId in retiredIds)
        {
            try
            {
                await PurgeRetiredReleaseAsync(db, releaseId, cancellationToken);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or SqliteException
                || S3Bucket.IsFailure(exception, cancellationToken))
            {
                logger.LogWarning("Could not clean up retired release {ReleaseId}. Will retry.", releaseId);
            }
        }

        // A crash can leave tus files after disk creation but before ContentCreated is persisted,
        // so terminal rows with a false flag must remain part of the periodic sweep.
        var terminalUploads = await db.UploadSessions.AsNoTracking()
            .Where(item => item.Status == UploadStatuses.Cancelled
                || item.Status == UploadStatuses.Expired
                || item.Status == UploadStatuses.Failed
                || item.Status == UploadStatuses.Ready)
            .Where(item => !retired.Any(release => release.Id == item.ReleaseId))
            .Select(u => new { u.Id, u.ArtifactId, u.DestinationId, u.FinalStorageKey })
            .ToListAsync(cancellationToken);
        foreach (var upload in terminalUploads)
        {
            var id = upload.Id;
            await using var operationLease = operationLeases.TryAcquire(id);
            if (operationLease is null)
            {
                continue;
            }
            await contentStore.DeleteAsync(id, cancellationToken);
            await MarkContentCleanedAsync(id, cancellationToken);
            if (upload.ArtifactId == null && upload.FinalStorageKey != null && upload.DestinationId.HasValue)
            {
                try
                {
                    await DeleteStoredAsync(upload.DestinationId, upload.FinalStorageKey, cancellationToken);
                    await db.UploadSessions.Where(u => u.Id == id)
                        .ExecuteUpdateAsync(s => s.SetProperty(u => u.FinalStorageKey, (string?)null), cancellationToken);
                }
                catch (Exception ex) when (S3Bucket.IsFailure(ex, cancellationToken))
                { logger.LogWarning("Could not clean up upload {UploadId}. Will retry.", id); }
            }
        }

        var currentArtifactIds = await db.Releases.AsNoTracking()
            .Where(release => release.CurrentArtifactId != null)
            .Select(release => release.CurrentArtifactId!.Value)
            .Union(db.ResourcePatches.Select(p => p.ArtifactId))
            .ToListAsync(cancellationToken);
        var referencedKeys = (await db.Artifacts.AsNoTracking()
            .Where(artifact => currentArtifactIds.Contains(artifact.Id))
            .Select(artifact => artifact.StorageKey)
            .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pendingKeys = await db.UploadSessions.AsNoTracking()
            .Where(upload => upload.FinalStorageKey != null
                && (upload.Status == UploadStatuses.Verifying
                    || upload.Status == UploadStatuses.WaitingRetry))
            .Select(upload => upload.FinalStorageKey!)
            .ToListAsync(cancellationToken);
        referencedKeys.UnionWith(pendingKeys);
        var orphanArtifacts = await db.Artifacts
            .Where(artifact => artifact.IsAvailable && !currentArtifactIds.Contains(artifact.Id))
            .ToListAsync(cancellationToken);
        foreach (var artifact in orphanArtifacts)
        {
            try
            {
                await DeleteStoredAsync(artifact.DestinationId, artifact.StorageKey, cancellationToken);
                artifact.IsAvailable = false;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || S3Bucket.IsFailure(ex, cancellationToken))
            { logger.LogWarning("Could not clean up artifact {ArtifactId}. Will retry.", artifact.Id); }
        }
        await db.SaveChangesAsync(cancellationToken);
        foreach (var file in Directory.EnumerateFiles(options.ArtifactsPath, "*.bin"))
        {
            var key = Path.GetFileName(file);
            if (!referencedKeys.Contains(key))
            {
                TryDeleteArtifact(key);
            }
        }
    }

    private async Task PurgeRetiredReleaseAsync(
        DistributishDbContext db,
        Guid releaseId,
        CancellationToken cancellationToken)
    {
        var uploads = db.UploadSessions.Where(upload => upload.ReleaseId == releaseId);
        var artifacts = db.Artifacts.Where(artifact => artifact.ReleaseId == releaseId);
        var uploadIds = await uploads.Select(upload => upload.Id)
            .ToListAsync(cancellationToken);
        foreach (var uploadId in uploadIds)
        {
            await using var operationLease = operationLeases.TryAcquire(uploadId);
            if (operationLease is null)
            {
                return;
            }

            await contentStore.DeleteAsync(uploadId, cancellationToken);
        }

        // Retirement is already committed. Keep the storage keys until every delete succeeds
        // so an interrupted sweep can retry even a partially cleaned release.
        var storageKeys = await artifacts.Select(a => new { a.DestinationId, a.StorageKey })
            .Union(uploads.Where(u => u.FinalStorageKey != null)
                .Select(u => new { u.DestinationId, StorageKey = u.FinalStorageKey! }))
            .ToListAsync(cancellationToken);
        foreach (var storageKey in storageKeys)
        {
            await DeleteStoredAsync(storageKey.DestinationId, storageKey.StorageKey, cancellationToken);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await uploads.ExecuteDeleteAsync(cancellationToken);
        await artifacts.ExecuteDeleteAsync(cancellationToken);
        await db.Releases.Where(release => release.Id == releaseId).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Cleaned up retired release {ReleaseId} and {FileCount} stored files.", releaseId, storageKeys.Count);
    }

    private async Task MarkContentCleanedAsync(string id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.UploadSessions
            .Where(item => item.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ContentCreated, false),
                cancellationToken);
    }

    private static async Task<(long Length, string Sha256)> HashPayloadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.Flush(flushToDisk: true);
        stream.Position = 0;
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return (stream.Length, Convert.ToHexString(hash));
    }

    private static async Task<(long Length, string Sha256)> HashFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return (stream.Length, Convert.ToHexString(hash));
    }

    private void TryDeleteArtifact(string storageKey)
    {
        try
        {
            File.Delete(options.GetArtifactPath(storageKey));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private async Task DeleteStoredAsync(Guid? destinationId, string storageKey, CancellationToken ct)
    {
        if (destinationId == null)
        {
            File.Delete(options.GetArtifactPath(storageKey));
            return;
        }
        using var bucket = await destinations.OpenAsync(destinationId.Value, ct);
        await bucket.AbortPartsAsync(storageKey, ct);
        await bucket.DeleteAsync(storageKey, ct);
    }
}

