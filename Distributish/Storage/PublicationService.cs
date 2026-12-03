using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed class PublicationService(
    IDbContextFactory<DistributishDbContext> dbFactory,
    UploadManagementService uploadManagement,
    DataRootOptions options,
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
                var publishedArtifact = await LoadCurrentArtifactAsync(db, release, cancellationToken);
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
            if (release.CurrentArtifactId is null)
            {
                throw new ManagementConflictException(
                    "The release does not have a ready installer.",
                    currentRevision: release.Revision);
            }

            var artifact = await LoadCurrentArtifactAsync(db, release, cancellationToken);
            var artifactPath = options.GetArtifactPath(artifact.StorageKey);
            if (!File.Exists(artifactPath) || new FileInfo(artifactPath).Length != artifact.Length)
            {
                throw new ManagementConflictException(
                    "The ready installer is unavailable.",
                    currentRevision: release.Revision);
            }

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

            var channelPublications = db.Releases.Where(item => item.AppId == release.AppId
                && item.ChannelId == release.ChannelId && item.PublicationOrder != null && !item.IsDiscarded);
            var latestOrder = await channelPublications.MaxAsync(item => item.PublicationOrder, cancellationToken);
            release.PublicationOrder = (latestOrder ?? 0) + 1;
            var now = timeProvider.GetUtcNow();
            release.PublishedAtUtc = now;
            release.Revision++;
            release.UpdatedAtUtc = now;
            await db.SaveChangesAsync(cancellationToken);
            // Retire old URLs in the same transaction. The periodic sweep reclaims their files and rows.
            await channelPublications.OrderByDescending(item => item.PublicationOrder).Skip(ReleasesPerChannel)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.IsDiscarded, true), cancellationToken);
            transaction.Commit();
            return PublishedReleaseView.From(release, artifact);
        }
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
        return artifact ?? throw new ManagementConflictException(
            "The ready installer is unavailable.",
            currentRevision: release.Revision);
    }
}
