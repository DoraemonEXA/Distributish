using Microsoft.EntityFrameworkCore;
using Distributish.Distribution;
using Microsoft.Net.Http.Headers;

namespace Distributish.Storage;

public sealed class StorefrontService(
    IDbContextFactory<DistributishDbContext> dbFactory,
    DataRootOptions storage,
    ReleaseStorageSettings destinations,
    ILogger<StorefrontService> logger,
    LogoService logos)
{
    public async Task<IReadOnlyList<StoreAppView>> ListAppsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var published = PublishedPackages(db);
        var featured = published.Where(package =>
            (package.Release.ChannelId == "stable" || !published.Any(other =>
                other.Release.AppId == package.Release.AppId && other.Release.ChannelId == "stable"))
            && !published.Any(other =>
                other.Release.AppId == package.Release.AppId
                && other.Release.ChannelId == package.Release.ChannelId
                && other.Release.Platform == package.Release.Platform
                && other.Release.Architecture == package.Release.Architecture
                && other.Release.Build > package.Release.Build));

        var releases = await SelectReleases(featured).ToListAsync(cancellationToken);
        return releases.GroupBy(item => item.Release.AppId)
            .Select(app => ToAppView(app.Key, app.ToArray()))
            .ToArray();
    }

    public async Task<StoreAppView?> GetAppAsync(string appId, bool includePrivate = false, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var packages = PublishedPackages(db, includePrivate).Where(package => package.Release.AppId == appId);
        var releases = await SelectReleases(packages).ToListAsync(cancellationToken);
        return releases.Count == 0 ? null
            : ToAppView(appId, releases);
    }

    private static StoreAppView ToAppView(string id, IReadOnlyList<StoreReleaseView> releases) =>
        new(id, releases[0].AppName, releases.Select(item => item.Release).ToArray(),
            releases[0].Description, ProjectDetails.SplitLinks(releases[0].ProjectLinks));

    public async Task<StoreReleaseView?> GetReleaseAsync(Guid id, bool includePrivate = false, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var packages = PublishedPackages(db, includePrivate).Where(package => package.Release.Id == id);
        return await SelectReleases(packages).SingleOrDefaultAsync(cancellationToken);
    }

    internal async Task<LogoContent?> GetLogoAsync(string appId, bool includePrivate, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var app = await PublishedPackages(db, includePrivate)
            .Where(package => package.Release.AppId == appId)
            .Select(package => new { package.Release.App.LogoStorageKey })
            .FirstOrDefaultAsync(cancellationToken);
        return app is null ? null : await logos.GetAsync(appId, app.LogoStorageKey, cancellationToken);
    }

    internal async Task<IResult?> GetDownloadAsync(Guid artifactId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var artifact = await db.Artifacts.AsNoTracking()
            .Where(a => a.Id == artifactId && a.IsAvailable && db.Releases.Any(r => r.Id == a.ReleaseId
                && !r.IsDiscarded && r.PublishedAtUtc != null && (r.CurrentArtifactId == a.Id ||
                    db.ResourcePatches.Any(p => p.ReleaseId == r.Id && p.ArtifactId == a.Id))))
            .SingleOrDefaultAsync(cancellationToken);
        if (artifact is null)
            return null;
        if (artifact.DestinationId.HasValue)
            return new BucketDownload(artifact, destinations, logger);

        FileStream? stream = null;
        try
        {
            stream = new FileStream(
                storage.GetArtifactPath(artifact.StorageKey),
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length == artifact.Length)
            {
                return Results.File(stream, "application/octet-stream", artifact.FileName,
                    lastModified: File.GetLastWriteTimeUtc(stream.SafeFileHandle),
                    entityTag: new EntityTagHeaderValue($"\"{artifact.Sha256}\""), enableRangeProcessing: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A retention sweep may have removed the file since the publication check.
        }
        if (stream is not null)
            await stream.DisposeAsync();
        return null;
    }

    private static IQueryable<PublishedPackage> PublishedPackages(DistributishDbContext db, bool includePrivate = false) =>
        from release in db.Releases.AsNoTracking()
        join file in db.Artifacts.AsNoTracking() on release.CurrentArtifactId equals file.Id into files
        from artifact in files.DefaultIfEmpty()
        where (includePrivate || release.App.IsPublicInStore)
            && !release.IsDiscarded && release.PublishedAtUtc != null && release.ResourceVersion == null
            && (release.CurrentArtifactId == null && release.ExternalUrl != null ||
                artifact != null && artifact.ReleaseId == release.Id && artifact.IsAvailable)
        select new PublishedPackage { Release = release, Artifact = artifact };

    private static IQueryable<StoreReleaseView> SelectReleases(IQueryable<PublishedPackage> packages) =>
        packages.OrderBy(item => item.Release.App.DisplayName).ThenBy(item => item.Release.AppId)
            .ThenByDescending(item => item.Release.ChannelId == "stable").ThenBy(item => item.Release.ChannelId)
            .ThenBy(item => item.Release.Platform).ThenBy(item => item.Release.Architecture)
            .ThenByDescending(item => item.Release.Build)
            .Select(item => new StoreReleaseView(item.Release.App.DisplayName,
                PublishedReleaseView.From(item.Release, item.Artifact), item.Release.App.Description, item.Release.App.ProjectLinks));

    private sealed class PublishedPackage
    {
        public required ReleaseDraft Release { get; init; }
        public ReleaseArtifact? Artifact { get; init; }
    }
}
