using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed class UploadManagementService(
    IDbContextFactory<DistributishDbContext> dbFactory,
    TimeProvider timeProvider,
    UploadMaintenanceSignal maintenanceSignal,
    UploadOperationLeases operationLeases,
    ReleaseStorageSettings destinations)
{
    public const long MaxInstallerBytes = 4L * 1024 * 1024 * 1024;
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(24);

    public async Task<UploadSessionView> CreateUploadAsync(
        Guid releaseId,
        CreateUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        var uploadId = Guid.NewGuid().ToString("N");
        return await CreateReservedUploadAsync(
            uploadId,
            releaseId,
            request.FileName,
            request.Length,
            request.Sha256,
            request,
            cancellationToken);
    }

    private async Task<UploadSessionView> CreateReservedUploadAsync(
        string uploadId,
        Guid releaseId,
        string fileName,
        long length,
        string sha256,
        CreateUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        uploadId = ValidateUploadId(uploadId);
        fileName = ValidateFileName(fileName);
        sha256 = ValidateSha256(sha256);
        if (length is < 0 or > MaxInstallerBytes)
        {
            throw new ManagementValidationException(
                "Installer length must be between 0 and {0} bytes.",
                MaxInstallerBytes);
        }

        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var expired = await db.UploadSessions.Where(s => s.ReleaseId == releaseId && s.MultipartId != null &&
            s.Status == UploadStatuses.Uploading && s.ExpiresAtUtcTicks <= now.UtcTicks)
            .Select(s => s.Id).FirstOrDefaultAsync(cancellationToken);
        if (expired != null) await ExpireUploadIfNeededAsync(expired, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var release = await db.Releases
            .SingleOrDefaultAsync(item => item.Id == releaseId && !item.IsDiscarded, cancellationToken)
            ?? throw new ManagementNotFoundException("Release '{0}' was not found.", releaseId);
        if (release.PublishedAtUtc is not null)
        {
            throw new ManagementConflictException(
                "Published releases cannot be changed.",
                currentRevision: release.Revision);
        }
        if (release.ResourceVersion is null && (request.Build is null || request.Patch != null || request.ResourceVersion != null)
            || release.ResourceVersion != null && (request.ResourceVersion is null || request.Build != null))
            throw new ManagementValidationException("Supply the version and file purpose for this draft.");
        if (release.ResourceVersion != request.ResourceVersion || release.ResourceVersion is null && release.Build != request.Build)
        {
            throw new ManagementConflictException(
                "The release build changed before the upload was created.",
                currentRevision: release.Revision);
        }
        if (release.ResourceVersion == null &&
            ((request.Platform != null && request.Platform != release.Platform)
                || (request.Architecture != null && request.Architecture != release.Architecture)))
        {
            throw new ManagementConflictException(
                "The release target changed before the upload was created.", currentRevision: release.Revision);
        }

        var patch = request.Patch;
        if (patch != null)
        {
            if (patch.SourceVersion <= 0 || patch.SourceVersion >= release.ResourceVersion
                || string.IsNullOrWhiteSpace(patch.Format) || patch.Format.Length > 64
                || patch.Format.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
                throw new ManagementValidationException("Invalid patch source version or format.");
            patch = patch with { SourceSha256 = ValidateSha256(patch.SourceSha256) };
        }
        if (release.ActiveUploadSessionId is not null)
        {
            var active = await db.UploadSessions
                .SingleOrDefaultAsync(item => item.Id == release.ActiveUploadSessionId, cancellationToken);
            if (active is not null
                && UploadStatuses.IsActive(active.Status)
                && active.ExpiresAtUtcTicks > now.UtcTicks
                && active.DeclaredLength == length
                && active.DeclaredSha256 == sha256
                && active.PatchSourceVersion == patch?.SourceVersion
                && active.PatchSourceSha256 == patch?.SourceSha256 && active.PatchFormat == patch?.Format)
            {
                if (active.MultipartId != null && !request.PreferDirect)
                    throw new ManagementConflictException("This upload uses direct multipart transfer. Resume it with a direct-capable client.",
                        currentRevision: release.Revision);
                await transaction.CommitAsync(cancellationToken);
                return await ToViewAsync(db, active, cancellationToken);
            }

            await using var activeLease = active is null ? null : operationLeases.TryAcquire(active.Id);
            if (active is not null
                && activeLease is not null
                && UploadStatuses.IsActive(active.Status)
                && active.ExpiresAtUtcTicks <= now.UtcTicks)
            {
                active.Status = UploadStatuses.Expired;
                active.ErrorCode = "expired";
                active.ErrorMessage = "The upload expired before it became ready.";
                active.UpdatedAtUtc = now;
                release.ActiveUploadSessionId = null;
                release.Revision++;
                release.UpdatedAtUtc = now;
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                throw new ManagementConflictException(
                    activeLease is null
                        ? "This release has an upload operation in progress."
                        : "This release already has an active upload.",
                    currentRevision: release.Revision);
            }
        }

        if (await db.UploadSessions.AnyAsync(item => item.Id == uploadId, cancellationToken))
        {
            throw new ManagementConflictException("Upload session '{0}' already exists.", [uploadId]);
        }

        var session = new UploadSession
        {
            Id = uploadId,
            DestinationId = await db.StorageDestinations.Where(item => item.Active)
                .Select(item => (Guid?)item.Id).SingleOrDefaultAsync(cancellationToken),
            ReleaseId = release.Id,
            ReleaseBuild = release.ResourceVersion ?? release.Build,
            ReleaseDisplayVersion = release.DisplayVersion,
            PatchSourceVersion = patch?.SourceVersion,
            PatchSourceSha256 = patch?.SourceSha256,
            PatchFormat = patch?.Format,
            CreatedOrder = (await db.UploadSessions
                .Where(item => item.ReleaseId == release.Id)
                .Select(item => (long?)item.CreatedOrder)
                .MaxAsync(cancellationToken) ?? 0) + 1,
            FileName = fileName,
            DeclaredLength = length,
            DeclaredSha256 = sha256,
            Status = UploadStatuses.Uploading,
            ExpiresAtUtcTicks = (now + SessionLifetime).UtcTicks,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        if (request.PreferDirect && session.DestinationId is Guid destinationId)
        {
            var supported = await db.StorageDestinations.Where(d => d.Id == destinationId)
                .Select(d => d.DirectUploads).SingleAsync(cancellationToken);
            if (supported == false)
                throw new DirectUploadUnavailableException();
            session.MultipartId = string.Empty;
            session.FinalStorageKey = $"{Guid.NewGuid():N}.bin";
        }
        db.UploadSessions.Add(session);
        var expectedRevision = release.Revision;
        release.ActiveUploadSessionId = session.Id;
        release.Revision++;
        release.UpdatedAtUtc = now;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            await ThrowDraftUpdateFailureAsync(db, releaseId, expectedRevision, cancellationToken);
            throw;
        }
        await transaction.CommitAsync(cancellationToken);
        return ToView(session, null);
    }

    public async Task ValidateUploadCreationAsync(
        Guid uploadId,
        Guid releaseId,
        string fileName,
        long length,
        string sha256,
        CancellationToken cancellationToken = default)
    {
        fileName = ValidateFileName(fileName);
        sha256 = ValidateSha256(sha256);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UploadSessions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == uploadId.ToString("N"), cancellationToken)
            ?? throw new ManagementNotFoundException("Upload session '{0}' was not found.", uploadId);
        if (session.ReleaseId != releaseId
            || session.FileName != fileName
            || session.DeclaredLength != length
            || session.DeclaredSha256 != sha256
            || session.MultipartId != null
            || session.ContentCreated
            || session.Status != UploadStatuses.Uploading
            || timeProvider.GetUtcNow().UtcTicks >= session.ExpiresAtUtcTicks)
        {
            throw new ManagementConflictException("The upload reservation does not match this content creation.");
        }
    }

    public async Task MarkContentCreatedAsync(
        Guid uploadId,
        CancellationToken cancellationToken = default,
        bool operationLeaseHeld = false)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var updated = await db.UploadSessions
            .Where(item => item.Id == uploadId.ToString("N")
                && item.Status == UploadStatuses.Uploading
                && !item.ContentCreated
                && (item.ExpiresAtUtcTicks > now.UtcTicks || operationLeaseHeld))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.ContentCreated, true)
                .SetProperty(item => item.UpdatedAtUtc, now),
                cancellationToken);
        if (updated == 0)
        {
            var session = await db.UploadSessions.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == uploadId.ToString("N"), cancellationToken)
                ?? throw new ManagementNotFoundException("Upload session '{0}' was not found.", uploadId);
            if (!session.ContentCreated)
            {
                throw new ManagementConflictException("Upload content could not be created.");
            }
        }
    }

    public async Task<UploadSessionView> GetUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        uploadId = ValidateUploadId(uploadId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UploadSessions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == uploadId
                && db.Releases.Any(release => release.Id == item.ReleaseId && !release.IsDiscarded),
                cancellationToken)
            ?? throw new ManagementNotFoundException("Upload session '{0}' was not found.", uploadId);
        return await ToViewAsync(db, session, cancellationToken);
    }

    public Task<UploadSessionView> GetUploadAsync(
        Guid uploadId,
        CancellationToken cancellationToken = default) =>
        GetUploadAsync(uploadId.ToString("N"), cancellationToken);

    public async Task RecordBytesReceivedAsync(
        string uploadId,
        long offset,
        CancellationToken cancellationToken = default,
        bool operationLeaseHeld = false)
    {
        uploadId = ValidateUploadId(uploadId);
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UploadSessions
            .SingleOrDefaultAsync(item => item.Id == uploadId, cancellationToken)
            ?? throw new ManagementNotFoundException("Upload session '{0}' was not found.", uploadId);
        if (session.Status != UploadStatuses.Uploading
            || (now.UtcTicks >= session.ExpiresAtUtcTicks && !operationLeaseHeld))
        {
            throw new ManagementConflictException("Upload session '{0}' is not writable.", [uploadId]);
        }
        if (offset < session.Offset || offset > session.DeclaredLength)
        {
            throw new ManagementConflictException("Upload offset is outside the accepted range.");
        }
        if (offset == session.Offset)
        {
            return;
        }
        session.Offset = offset;
        session.ExpiresAtUtcTicks = (now + SessionLifetime).UtcTicks;
        session.UpdatedAtUtc = now;
        await db.SaveChangesAsync(cancellationToken);
    }

    public Task RecordBytesReceivedAsync(
        Guid uploadId,
        long offset,
        CancellationToken cancellationToken = default,
        bool operationLeaseHeld = false) =>
        RecordBytesReceivedAsync(uploadId.ToString("N"), offset, cancellationToken, operationLeaseHeld);

    public async Task MarkUploadCompleteAsync(
        string uploadId,
        CancellationToken cancellationToken = default,
        bool operationLeaseHeld = false)
    {
        uploadId = ValidateUploadId(uploadId);
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UploadSessions
            .SingleOrDefaultAsync(item => item.Id == uploadId, cancellationToken)
            ?? throw new ManagementNotFoundException("Upload session '{0}' was not found.", uploadId);
        if (session.Status is UploadStatuses.Verifying or UploadStatuses.WaitingRetry or UploadStatuses.Ready)
        {
            return;
        }
        if (session.Status != UploadStatuses.Uploading
            || (now.UtcTicks >= session.ExpiresAtUtcTicks && !operationLeaseHeld))
        {
            throw new ManagementConflictException("Upload session '{0}' cannot be completed.", [uploadId]);
        }
        session.Offset = session.DeclaredLength;
        session.Status = UploadStatuses.Verifying;
        session.ErrorCode = null;
        session.ErrorMessage = null;
        session.UpdatedAtUtc = now;
        await db.SaveChangesAsync(cancellationToken);
        maintenanceSignal.Pulse();
    }

    public Task MarkUploadCompleteAsync(
        Guid uploadId,
        CancellationToken cancellationToken = default,
        bool operationLeaseHeld = false) =>
        MarkUploadCompleteAsync(uploadId.ToString("N"), cancellationToken, operationLeaseHeld);

    public async Task CancelUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        uploadId = ValidateUploadId(uploadId);
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = await db.UploadSessions
            .SingleOrDefaultAsync(item => item.Id == uploadId, cancellationToken)
            ?? throw new ManagementNotFoundException("Upload session '{0}' was not found.", uploadId);
        if (session.Status == UploadStatuses.Ready)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        if (session.Status is UploadStatuses.Cancelled or UploadStatuses.Expired or UploadStatuses.Failed)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var release = await db.Releases.SingleAsync(item => item.Id == session.ReleaseId, cancellationToken);
        if (release.PublishedAtUtc is not null)
        {
            throw new ManagementConflictException(
                "Published releases cannot be changed.",
                currentRevision: release.Revision);
        }
        session.Status = UploadStatuses.Cancelled;
        session.ErrorCode = "cancelled";
        session.ErrorMessage = "The upload was cancelled.";
        session.UpdatedAtUtc = now;
        if (release.ActiveUploadSessionId == session.Id)
        {
            release.ActiveUploadSessionId = null;
            release.Revision++;
            release.UpdatedAtUtc = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        maintenanceSignal.Pulse();
    }

    public Task CancelUploadAsync(
        Guid uploadId,
        CancellationToken cancellationToken = default) =>
        CancelUploadAsync(uploadId.ToString("N"), cancellationToken);

    public async Task<DraftView> RemoveCurrentArtifactAsync(
        Guid releaseId,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var release = await db.Releases.SingleOrDefaultAsync(
            item => item.Id == releaseId && !item.IsDiscarded,
            cancellationToken)
            ?? throw new ManagementNotFoundException("Release '{0}' was not found.", releaseId);
        if (release.PublishedAtUtc is not null)
        {
            throw new ManagementConflictException(
                "Published releases cannot be changed.",
                currentRevision: release.Revision);
        }
        if (release.Revision != expectedRevision)
        {
            throw new ManagementConflictException(
                "The release changed after revision {0}.",
                [expectedRevision],
                currentRevision: release.Revision);
        }
        if (release.ActiveUploadSessionId is not null)
        {
            throw new ManagementConflictException(
                "Cancel the active upload before removing the current installer.",
                currentRevision: release.Revision);
        }
        if (release.CurrentArtifactId is not null)
        {
            release.CurrentArtifactId = null;
            release.Revision++;
            release.UpdatedAtUtc = now;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                await ThrowDraftUpdateFailureAsync(db, releaseId, expectedRevision, cancellationToken);
                throw;
            }
            maintenanceSignal.Pulse();
        }
        return await BuildDraftViewAsync(db, release, cancellationToken);
    }

    public void RequestMaintenance() => maintenanceSignal.Pulse();

    internal static string ValidateUploadId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 64
            || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new ManagementValidationException("Upload ID is invalid.");
        }
        return value;
    }

    public Task ExpireUploadIfNeededAsync(
        Guid uploadId,
        CancellationToken cancellationToken = default) =>
        ExpireUploadIfNeededAsync(uploadId.ToString("N"), cancellationToken);

    public async Task ExpireUploadIfNeededAsync(
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.UploadSessions.AnyAsync(item => item.Id == uploadId && item.ExpiresAtUtcTicks <= now.UtcTicks
                && (item.Status == UploadStatuses.Uploading || item.Status == UploadStatuses.Verifying ||
                    item.Status == UploadStatuses.WaitingRetry), cancellationToken))
            return;
        await using var operationLease = operationLeases.TryAcquire(uploadId);
        if (operationLease is null)
        {
            return;
        }
        var pending = await db.UploadSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == uploadId, cancellationToken);
        if (pending is { MultipartId.Length: > 0, SealedETag: null, Status: UploadStatuses.Uploading })
        {
            using var bucket = await destinations.OpenAsync(pending.DestinationId!.Value, cancellationToken);
            await MultipartUploads.RefreshExpiryAsync(db, pending, bucket, cancellationToken);
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = await db.UploadSessions
            .SingleOrDefaultAsync(item => item.Id == uploadId, cancellationToken);
        if (session is null || !UploadStatuses.IsActive(session.Status) || session.ExpiresAtUtcTicks > now.UtcTicks)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var release = await db.Releases.SingleAsync(item => item.Id == session.ReleaseId, cancellationToken);
        if (release.PublishedAtUtc is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        session.Status = UploadStatuses.Expired;
        session.ErrorCode = "expired";
        session.ErrorMessage = "The upload expired before it became ready.";
        session.UpdatedAtUtc = now;
        if (release.ActiveUploadSessionId == session.Id)
        {
            release.ActiveUploadSessionId = null;
            release.Revision++;
            release.UpdatedAtUtc = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static string ValidateFileName(string value)
    {
        value = value?.Trim() ?? string.Empty;
        if (value.Length is < 1 or > 255 || value != Path.GetFileName(value))
        {
            throw new ManagementValidationException("File name must contain 1-255 safe characters.");
        }
        return value;
    }

    private static string ValidateSha256(string value)
    {
        value = value?.Trim().ToUpperInvariant() ?? string.Empty;
        if (value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new ManagementValidationException("SHA-256 must contain 64 hexadecimal characters.");
        }
        return value;
    }

    internal static async Task<UploadSessionView> ToViewAsync(
        DistributishDbContext db,
        UploadSession session,
        CancellationToken cancellationToken)
    {
        ArtifactView? artifact = null;
        if (session.ArtifactId is { } artifactId)
        {
            var entity = await db.Artifacts.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == artifactId, cancellationToken);
            if (entity is not null)
            {
                artifact = ToView(entity, includeInspection: true);
            }
        }
        return ToView(session, artifact);
    }

    internal static UploadSessionView ToView(UploadSession session, ArtifactView? artifact) => new(
        session.Id,
        session.ReleaseId,
        session.FileName,
        session.DeclaredLength,
        session.DeclaredSha256,
        session.Offset,
        session.Status,
        new DateTimeOffset(session.ExpiresAtUtcTicks, TimeSpan.Zero),
        session.ErrorCode,
        session.ErrorMessage,
        artifact,
        session.ContentCreated ? $"/api/v1/manage/upload-content/{session.Id}" : null,
        session.PatchSourceVersion is long source ? new PatchSource(source, session.PatchSourceSha256!, session.PatchFormat!) : null,
        session.MultipartId != null, session.SealedETag != null);

    internal static ArtifactView ToView(ReleaseArtifact artifact, bool includeInspection = false) => new(
        artifact.Id,
        artifact.FileName,
        artifact.Length,
        artifact.Sha256,
        includeInspection ? ArtifactInspectionService.Deserialize(artifact.InspectionJson) : null);

    private static async Task ThrowDraftUpdateFailureAsync(
        DistributishDbContext db,
        Guid releaseId,
        long expectedRevision,
        CancellationToken cancellationToken)
    {
        var current = await db.Releases.AsNoTracking()
            .Where(item => item.Id == releaseId && !item.IsDiscarded)
            .Select(item => new { item.Revision, item.PublishedAtUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (current is null)
        {
            throw new ManagementNotFoundException("Release '{0}' was not found.", releaseId);
        }
        if (current.PublishedAtUtc is not null)
        {
            throw new ManagementConflictException(
                "Published releases cannot be changed.",
                currentRevision: current.Revision);
        }
        throw new ManagementConflictException(
            "The release changed after revision {0}.",
            [expectedRevision],
            currentRevision: current.Revision);
    }

    internal static async Task<DraftView> BuildDraftViewAsync(
        DistributishDbContext db,
        ReleaseDraft release,
        CancellationToken cancellationToken)
    {
        ArtifactView? artifact = null;
        if (release.CurrentArtifactId is { } artifactId)
        {
            var entity = await db.Artifacts.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == artifactId, cancellationToken);
            artifact = entity is null ? null : ToView(entity, includeInspection: true);
        }
        UploadSessionView? upload = null;
        if (release.ActiveUploadSessionId is { } uploadId)
        {
            var entity = await db.UploadSessions.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == uploadId, cancellationToken);
            if (entity is not null && UploadStatuses.IsActive(entity.Status))
            {
                upload = await ToViewAsync(db, entity, cancellationToken);
            }
        }
        var latestEntity = await db.UploadSessions.AsNoTracking()
            .Where(item => item.ReleaseId == release.Id)
            .OrderByDescending(item => item.CreatedOrder)
            .FirstOrDefaultAsync(cancellationToken);
        var latestUpload = latestEntity is null
            ? null
            : await ToViewAsync(db, latestEntity, cancellationToken);
        return new DraftView(
            release.Id,
            release.AppId,
            release.ChannelId,
            release.Platform,
            release.Architecture,
            release.DisplayVersion,
            release.Build,
            release.ReleaseNotes,
            release.Revision,
            artifact,
            upload,
            latestUpload,
            release.ResourceVersion,
            release.RuntimeVersion,
            release.ResourceVersion == null ? null : await db.CompatibleInstallers.AsNoTracking()
                .Where(i => i.ResourceReleaseId == release.Id).OrderBy(i => i.Build).ToListAsync(cancellationToken),
            release.ResourceVersion == null ? null : await GetPatchesAsync(db, release.Id, cancellationToken),
            release.ExternalUrl);
    }

    internal static Task<List<PatchView>> GetPatchesAsync(DistributishDbContext db, Guid id, CancellationToken ct) =>
        (from patch in db.ResourcePatches.AsNoTracking()
         join artifact in db.Artifacts.AsNoTracking() on patch.ArtifactId equals artifact.Id
         where patch.ReleaseId == id && artifact.ReleaseId == id && artifact.IsAvailable
         orderby patch.SourceVersion, patch.Format, artifact.Id
         select new PatchView(new PatchSource(patch.SourceVersion, patch.SourceSha256, patch.Format),
             ToView(artifact))).ToListAsync(ct);
}

