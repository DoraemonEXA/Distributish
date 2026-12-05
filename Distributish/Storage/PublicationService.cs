using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed class PublicationService(
    IDbContextFactory<DistributishDbContext> dbFactory,
    UploadManagementService uploadManagement,
    ReleaseManifests manifests,
    DataRootOptions options,
    ReleaseStorageSettings destinations,
    TimeProvider timeProvider)
{
    private const int ReleasesPerChannel = 5;

    public async Task<PublishedReleaseView> PublishAsync(
        Guid releaseId,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        await ExpireActiveUploadAsync(releaseId, cancellationToken);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // A slow bucket must not hold SQLite's writer lock. The transaction below
        // rechecks the revision and every artifact ID before committing publication.
        var candidates = await db.Artifacts.AsNoTracking().Where(a => a.ReleaseId == releaseId && a.IsAvailable
            && db.Releases.Any(r => r.Id == releaseId && r.PublishedAtUtc == null && !r.IsDiscarded
                && r.Revision == expectedRevision && r.ActiveUploadSessionId == null
                && (r.CurrentArtifactId == a.Id || db.ResourcePatches.Any(p => p.ReleaseId == r.Id && p.ArtifactId == a.Id))))
            .ToListAsync(cancellationToken);
        var ready = new HashSet<Guid>();
        foreach (var candidate in candidates)
        {
            if (await FileIsReadyAsync(candidate, cancellationToken)) ready.Add(candidate.Id);
        }
        await db.Database.OpenConnectionAsync(cancellationToken);

        SqliteTransaction transaction;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            throw new ManagementConflictException("Publishing is busy. Retry the request.");
        }

        await using (transaction)
        {
            db.Database.UseTransaction(transaction);
            var release = await db.Releases
                .SingleOrDefaultAsync(item => item.Id == releaseId && !item.IsDiscarded, cancellationToken)
                ?? throw new ManagementNotFoundException("Release '{0}' was not found.", releaseId);

            if (release.PublishedAtUtc is not null)
            {
                var publishedArtifact = release.CurrentArtifactId == null ? null :
                    await LoadCurrentArtifactAsync(db, release, cancellationToken);
                transaction.Commit();
                return PublishedReleaseView.From(release, publishedArtifact);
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
                    "Cancel or wait for the active upload before publishing this release.",
                    currentRevision: release.Revision);
            }
            if (release.CurrentArtifactId is null && (release.ResourceVersion != null || release.ExternalUrl == null))
            {
                throw new ManagementConflictException(
                    release.ResourceVersion == null ? "Upload an installer or save an external download link before publishing." : "The release does not have a ready resource pack.",
                    currentRevision: release.Revision);
            }

            var artifact = release.CurrentArtifactId == null ? null : await LoadCurrentArtifactAsync(db, release, cancellationToken);
            if (artifact != null && !ready.Contains(artifact.Id))
                throw UnavailableFile(release);

            if (release.ResourceVersion is long version)
            {
                await SignResourceAsync(db, release, artifact!, version, ready, cancellationToken);
            }
            else
            {
                await AdvanceInstallerBuildAsync(db, release, cancellationToken);
                if (artifact != null) manifests.Sign(release, artifact, null, null);
            }

            var publications = db.Releases.Where(item => item.AppId == release.AppId
                && item.ChannelId == release.ChannelId && item.PublicationOrder != null && !item.IsDiscarded);
            var latestOrder = await publications.MaxAsync(item => item.PublicationOrder, cancellationToken);
            release.PublicationOrder = (latestOrder ?? 0) + 1;
            var now = timeProvider.GetUtcNow();
            release.PublishedAtUtc = now;
            release.Revision++;
            release.UpdatedAtUtc = now;
            await db.SaveChangesAsync(cancellationToken);
            var resources = release.ResourceVersion != null;
            var stale = await publications.Where(item => (item.ResourceVersion != null) == resources)
                .OrderByDescending(item => item.PublicationOrder).Skip(ReleasesPerChannel)
                .ToListAsync(cancellationToken);
            foreach (var item in stale)
                db.ReleaseHistory.Add(ReleaseHistoryEntry.Retire(item, ReleaseHistoryStatus.Stale, now));
            await db.SaveChangesAsync(cancellationToken);
            transaction.Commit();
            return PublishedReleaseView.From(release, artifact);
        }
    }

    private async Task SignResourceAsync(DistributishDbContext db, ReleaseDraft release, ReleaseArtifact full,
        long version, HashSet<Guid> ready, CancellationToken cancellationToken)
    {
        var installers = await db.CompatibleInstallers.Where(i => i.ResourceReleaseId == release.Id)
            .OrderBy(i => i.Build).ToListAsync(cancellationToken);
        if (installers.Count == 0)
            throw new ManagementConflictException("Choose at least one compatible installer.", currentRevision: release.Revision);
        var eligible = await ReleaseManagementService.InstallerOptions(db, release).ToListAsync(cancellationToken);
        foreach (var installer in installers)
        {
            if (!eligible.Any(i => i.Id == installer.InstallerReleaseId && i.Build == installer.Build))
                throw new ManagementConflictException("Installer {0} (build {1}) is no longer available.",
                    [installer.InstallerReleaseId, installer.Build], currentRevision: release.Revision);
            var watermark = await db.ResourceWatermarks.FindAsync(
                [installer.InstallerReleaseId, release.RuntimeVersion!], cancellationToken);
            if (watermark == null)
            {
                watermark = new ResourceWatermark { InstallerReleaseId = installer.InstallerReleaseId,
                    RuntimeVersion = release.RuntimeVersion! };
                db.ResourceWatermarks.Add(watermark);
            }
            if (version <= watermark.HighestVersion)
                throw new ManagementConflictException("Installer {0} (build {1}) already received resource version {2}.",
                    [installer.InstallerReleaseId, installer.Build, watermark.HighestVersion], currentRevision: release.Revision);
            watermark.HighestVersion = version;
        }
        var files = await (from patch in db.ResourcePatches.AsNoTracking()
                           where patch.ReleaseId == release.Id
                           join file in db.Artifacts.AsNoTracking() on patch.ArtifactId equals file.Id into linked
                           from file in linked.DefaultIfEmpty()
                           orderby patch.SourceVersion, patch.Format, patch.ArtifactId
                           select new { Patch = patch, File = file }).ToListAsync(cancellationToken);
        var patches = new List<PatchView>(files.Count);
        foreach (var row in files)
        {
            var patch = row.Patch;
            if (patch.SourceVersion <= 0 || patch.SourceVersion >= version ||
                row.File is not { IsAvailable: true } file || file.ReleaseId != release.Id || !ready.Contains(file.Id))
                throw new ManagementConflictException("A patch is unavailable or has an invalid source version.",
                    currentRevision: release.Revision);
            patches.Add(new PatchView(new PatchSource(patch.SourceVersion, patch.SourceSha256, patch.Format),
                UploadManagementService.ToView(file)));
        }
        manifests.Sign(release, full, installers, patches);
    }

    private async Task<bool> FileIsReadyAsync(ReleaseArtifact artifact, CancellationToken ct)
    {
        try { return await destinations.IsReadyAsync(artifact, options, ct); }
        catch (Exception ex) when (S3Bucket.IsFailure(ex, ct))
        { throw new ManagementConflictException("Release storage is unavailable. Retry the request."); }
    }

    private static ManagementConflictException UnavailableFile(ReleaseDraft release) => new(
        release.ResourceVersion == null ? "The ready installer is unavailable." : "The ready resource pack is unavailable.",
        currentRevision: release.Revision);

    private static async Task AdvanceInstallerBuildAsync(DistributishDbContext db, ReleaseDraft release, CancellationToken cancellationToken)
    {
        var target = await db.PublishedTargetFor(release).SingleOrDefaultAsync(cancellationToken);
        if (target is not null && release.Build <= target.HighestBuild)
        {
            throw new ManagementConflictException(
                "Build {0} must be greater than the highest published build {1} for this target.",
                [release.Build, target.HighestBuild],
                currentRevision: release.Revision,
                highestPublishedBuild: target.HighestBuild);
        }

        if (target is null)
        {
            target = new PublishedInstallerTarget
            {
                AppId = release.AppId,
                ChannelId = release.ChannelId,
                Platform = release.Platform,
                Architecture = release.Architecture
            };
            db.PublishedInstallerTargets.Add(target);
        }
        target.HighestBuild = release.Build;
    }

    private async Task ExpireActiveUploadAsync(Guid releaseId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var activeUploadId = await db.Releases.AsNoTracking()
            .Where(item => item.Id == releaseId && !item.IsDiscarded && item.PublishedAtUtc == null)
            .Select(item => item.ActiveUploadSessionId)
            .SingleOrDefaultAsync(cancellationToken);
        if (activeUploadId is not null)
        {
            await uploadManagement.ExpireUploadIfNeededAsync(activeUploadId, cancellationToken);
        }
    }

    private static async Task<ReleaseArtifact> LoadCurrentArtifactAsync(
        DistributishDbContext db,
        ReleaseDraft release,
        CancellationToken cancellationToken)
    {
        var artifact = release.CurrentArtifactId is { } artifactId
            ? await db.Artifacts.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == artifactId && item.ReleaseId == release.Id && item.IsAvailable,
                cancellationToken)
            : null;
        return artifact ?? throw UnavailableFile(release);
    }
}
