using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed partial class ReleaseManagementService(
    IDbContextFactory<DistributishDbContext> dbFactory,
    LogoService logoService,
    TimeProvider timeProvider,
    UploadManagementService uploadManagement)
{
    public async Task<IReadOnlyList<AppView>> ListAppsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var apps = await db.Apps
            .AsNoTracking()
            .Include(app => app.Channels)
            .OrderBy(app => app.Id)
            .ToListAsync(cancellationToken);
        return apps.Select(ToView).ToArray();
    }

    public async Task<AppView> GetAppAsync(string id, CancellationToken cancellationToken = default)
    {
        id = NormalizeIdentifier(id, "App ID");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var app = await db.Apps
            .AsNoTracking()
            .Include(item => item.Channels)
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
            ?? throw new ManagementNotFoundException("App '{0}' was not found.", id);
        return ToView(app);
    }

    public async Task<AppView> CreateAppAsync(
        CreateAppRequest request,
        CancellationToken cancellationToken = default)
    {
        var id = NormalizeIdentifier(request.Id, "App ID");
        var displayName = RequireText(request.DisplayName, "Display name", 160);
        var now = timeProvider.GetUtcNow();
        var app = new DistributionApp
        {
            Id = id,
            DisplayName = displayName,
            Description = ProjectDetails.ValidateDescription(request.Description),
            ProjectLinks = ProjectDetails.ValidateLinks(request.ProjectLinks),
            IsPublicInStore = request.IsPublicInStore,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            Channels =
            [
                new DistributionChannel
                {
                    AppId = id,
                    Id = "stable",
                    CreatedAtUtc = now
                }
            ]
        };

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        db.Apps.Add(app);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (IsUniqueConstraint(exception))
        {
            throw new ManagementConflictException("App '{0}' already exists.", [id]);
        }
        return ToView(app);
    }

    public async Task<AppView> UpdateAppAsync(
        string id,
        UpdateAppRequest request,
        CancellationToken cancellationToken = default)
    {
        id = NormalizeIdentifier(id, "App ID");
        var displayName = RequireText(request.DisplayName, "Display name", 160);
        var description = ProjectDetails.ValidateDescription(request.Description);
        var links = ProjectDetails.ValidateLinks(request.ProjectLinks);
        var updateLinks = request.ProjectLinks != null;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var updated = await db.Apps
            .Where(app => app.Id == id && app.Revision == request.ExpectedRevision)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(app => app.DisplayName, displayName)
                .SetProperty(app => app.Description, app => request.Description != null ? description : app.Description)
                .SetProperty(app => app.ProjectLinks, app => updateLinks ? links : app.ProjectLinks)
                .SetProperty(app => app.IsPublicInStore, app => request.IsPublicInStore ?? app.IsPublicInStore)
                .SetProperty(app => app.Revision, app => app.Revision + 1)
                .SetProperty(app => app.UpdatedAtUtc, timeProvider.GetUtcNow()),
                cancellationToken);
        if (updated == 0)
        {
            await ThrowAppUpdateFailureAsync(id, request.ExpectedRevision, cancellationToken);
        }
        return await GetAppAsync(id, cancellationToken);
    }

    public async Task<AppView> SetLogoAsync(
        string id,
        Stream png,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        id = NormalizeIdentifier(id, "App ID");
        await using (var readDb = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var current = await readDb.Apps.AsNoTracking()
                .Where(app => app.Id == id)
                .Select(app => new { app.Revision })
                .SingleOrDefaultAsync(cancellationToken)
                ?? throw new ManagementNotFoundException("App '{0}' was not found.", id);
            if (current.Revision != expectedRevision)
            {
                throw new ManagementConflictException("The app changed before the logo was saved.", currentRevision: current.Revision);
            }
        }

        var storageKey = await logoService.SaveValidatedPngAsync(png, cancellationToken);
        try
        {
            await using var updateDb = await dbFactory.CreateDbContextAsync(cancellationToken);
            var updated = await updateDb.Apps
                .Where(app => app.Id == id && app.Revision == expectedRevision)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(app => app.LogoStorageKey, storageKey)
                    .SetProperty(app => app.Revision, app => app.Revision + 1)
                    .SetProperty(app => app.UpdatedAtUtc, timeProvider.GetUtcNow()),
                    cancellationToken);
            if (updated == 0)
            {
                await ThrowAppUpdateFailureAsync(id, expectedRevision, cancellationToken);
            }
        }
        catch
        {
            logoService.DeleteIfPresent(storageKey);
            throw;
        }

        // Keep the prior immutable file so a request that resolved the old key before
        // the database update can still finish. Orphan cleanup belongs to maintenance.
        return await GetAppAsync(id, cancellationToken);
    }

    public async Task<AppView> CreateChannelAsync(
        string appId,
        CreateChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        appId = NormalizeIdentifier(appId, "App ID");
        var channelId = NormalizeIdentifier(request.Id, "Channel ID");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Apps.AnyAsync(app => app.Id == appId, cancellationToken))
        {
            throw new ManagementNotFoundException("App '{0}' was not found.", appId);
        }
        db.Channels.Add(new DistributionChannel
        {
            AppId = appId,
            Id = channelId,
            CreatedAtUtc = timeProvider.GetUtcNow()
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (IsUniqueConstraint(exception))
        {
            throw new ManagementConflictException("Channel '{0}' already exists.", [$"{appId}/{channelId}"]);
        }
        return await GetAppAsync(appId, cancellationToken);
    }

    public async Task<IReadOnlyList<DraftView>> ListDraftsAsync(
        string appId,
        CancellationToken cancellationToken = default)
    {
        appId = NormalizeIdentifier(appId, "App ID");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var drafts = await db.Releases.AsNoTracking()
            .Where(release => release.AppId == appId
                && !release.IsDiscarded
                && release.PublishedAtUtc == null)
            .ToListAsync(cancellationToken);
        var activeIds = drafts
            .Select(item => item.ActiveUploadSessionId)
            .Where(id => id is not null)
            .Distinct()
            .ToArray();
        foreach (var activeId in activeIds)
        {
            await uploadManagement.ExpireUploadIfNeededAsync(activeId!, cancellationToken);
        }
        if (activeIds.Length > 0)
        {
            drafts = await db.Releases.AsNoTracking()
                .Where(release => release.AppId == appId
                    && !release.IsDiscarded
                    && release.PublishedAtUtc == null)
                .ToListAsync(cancellationToken);
        }
        var result = new List<DraftView>(drafts.Count);
        foreach (var draft in drafts.OrderByDescending(release => release.UpdatedAtUtc))
        {
            result.Add(await UploadManagementService.BuildDraftViewAsync(db, draft, cancellationToken));
        }
        return result;
    }

    public async Task<DraftView> GetDraftAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var draft = await db.Releases.AsNoTracking()
            .SingleOrDefaultAsync(release => release.Id == id
                && !release.IsDiscarded
                && release.PublishedAtUtc == null, cancellationToken)
            ?? throw new ManagementNotFoundException("Release '{0}' was not found.", id);
        if (draft.ActiveUploadSessionId is { } activeId)
        {
            await uploadManagement.ExpireUploadIfNeededAsync(activeId, cancellationToken);
            draft = await db.Releases.AsNoTracking()
                .SingleOrDefaultAsync(release => release.Id == id
                    && !release.IsDiscarded
                    && release.PublishedAtUtc == null, cancellationToken)
                ?? throw new ManagementNotFoundException("Release '{0}' was not found.", id);
        }
        return await UploadManagementService.BuildDraftViewAsync(db, draft, cancellationToken);
    }

    public async Task<DraftView> CreateDraftAsync(
        CreateDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        var appId = NormalizeIdentifier(request.AppId, "App ID");
        var channelId = NormalizeIdentifier(request.ChannelId, "Channel ID");
        var platform = NormalizeIdentifier(request.Platform, "Platform");
        var architecture = NormalizeIdentifier(request.Architecture, "Architecture");
        var displayVersion = RequireText(request.DisplayVersion, "Display version", 100);
        ValidateBuild(request.Build);
        var notes = ValidateNotes(request.ReleaseNotes);
        var now = timeProvider.GetUtcNow();

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Channels.AnyAsync(
            channel => channel.AppId == appId && channel.Id == channelId,
            cancellationToken))
        {
            throw new ManagementNotFoundException("Channel '{0}' was not found.", $"{appId}/{channelId}");
        }

        var release = new ReleaseDraft
        {
            Id = Guid.NewGuid(),
            AppId = appId,
            ChannelId = channelId,
            Platform = platform,
            Architecture = architecture,
            DisplayVersion = displayVersion,
            Build = request.Build,
            ReleaseNotes = notes,
            ExternalUrl = ProjectDetails.ValidateUrl(request.ExternalUrl),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.Releases.Add(release);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (IsUniqueConstraint(exception))
        {
            db.ChangeTracker.Clear();
            var existing = await db.InstallerReleasesForTarget(release)
                .Where(item => item.Build == request.Build)
                .Select(item => new { item.Id, item.PublishedAtUtc })
                .SingleOrDefaultAsync(cancellationToken);
            if (existing is not null)
            {
                var highestPublishedBuild = existing.PublishedAtUtc is null
                    ? null
                    : await db.HighestPublishedInstallerBuildAsync(release, cancellationToken);
                throw new ManagementConflictException(
                    existing.PublishedAtUtc is null
                        ? "An active package draft already exists for this target and build."
                        : "A published release already exists for this target and build.",
                    existingReleaseId: existing.Id,
                    highestPublishedBuild: highestPublishedBuild);
            }
            throw;
        }
        return ToView(release);
    }

    public async Task<DraftView> UpdateDraftAsync(
        Guid id,
        UpdateDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        var displayVersion = RequireText(request.DisplayVersion, "Display version", 100);
        ValidateBuild(request.Build);
        var notes = ValidateNotes(request.ReleaseNotes);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var externalUrl = ProjectDetails.ValidateUrl(request.ExternalUrl);
        var current = await db.Releases.AsNoTracking()
            .SingleOrDefaultAsync(release => release.Id == id && !release.IsDiscarded, cancellationToken)
            ?? throw new ManagementNotFoundException("Release '{0}' was not found.", id);
        if (current.PublishedAtUtc is not null)
        {
            throw new ManagementConflictException(
                "Published releases cannot be changed.",
                currentRevision: current.Revision);
        }
        if (current.Revision != request.ExpectedRevision)
        {
            throw new ManagementConflictException(
                "The release changed after revision {0}.",
                [request.ExpectedRevision],
                currentRevision: current.Revision);
        }
        if (current.ResourceVersion != null)
            throw new ManagementValidationException("Use the resource draft editor for this release.");
        var platform = request.Platform is null ? current.Platform : NormalizeIdentifier(request.Platform, "Platform");
        var architecture = request.Architecture is null ? current.Architecture : NormalizeIdentifier(request.Architecture, "Architecture");
        if (current.ActiveUploadSessionId is not null
            && (current.Build != request.Build || current.Platform != platform || current.Architecture != architecture))
        {
            throw new ManagementConflictException(
                "Wait for the active upload to finish or cancel it before changing the target or build.",
                currentRevision: current.Revision);
        }
        try
        {
            var updated = await db.Releases
                .Where(release => release.Id == id
                    && !release.IsDiscarded
                    && release.PublishedAtUtc == null
                    && release.Revision == request.ExpectedRevision)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(release => release.DisplayVersion, displayVersion)
                    .SetProperty(release => release.Platform, platform)
                    .SetProperty(release => release.Architecture, architecture)
                    .SetProperty(release => release.Build, request.Build)
                    .SetProperty(release => release.ReleaseNotes, notes)
                    .SetProperty(release => release.ExternalUrl, release => request.ExternalUrl != null ? externalUrl : release.ExternalUrl)
                    .SetProperty(release => release.Revision, release => release.Revision + 1)
                    .SetProperty(release => release.UpdatedAtUtc, timeProvider.GetUtcNow()),
                    cancellationToken);
            if (updated == 0)
            {
                await ThrowDraftUpdateFailureAsync(db, id, request.ExpectedRevision, cancellationToken);
            }
        }
        catch (Exception exception) when (IsUniqueConstraint(exception))
        {
            db.ChangeTracker.Clear();
            current.Platform = platform;
            current.Architecture = architecture;
            var conflicting = await db.InstallerReleasesForTarget(current)
                .Where(item => item.Id != id && item.Build == request.Build)
                .Select(item => new { item.Id, item.PublishedAtUtc })
                .SingleOrDefaultAsync(cancellationToken);
            if (conflicting is not null)
            {
                var highestPublishedBuild = conflicting.PublishedAtUtc is null
                    ? null
                    : await db.HighestPublishedInstallerBuildAsync(current, cancellationToken);
                throw new ManagementConflictException(
                    conflicting.PublishedAtUtc is null
                        ? "Another active package draft already uses this target and build."
                        : "A published release already exists for this target and build.",
                    existingReleaseId: conflicting.Id,
                    currentRevision: current.Revision,
                    highestPublishedBuild: highestPublishedBuild);
            }
            var release = await db.Releases.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
            throw new ManagementConflictException(
                "Another active package draft already uses this target and build.",
                currentRevision: release?.Revision);
        }
        return await GetDraftAsync(id, cancellationToken);
    }

    public async Task DiscardDraftAsync(
        Guid id,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var release = await db.Releases
            .SingleOrDefaultAsync(item => item.Id == id && !item.IsDiscarded, cancellationToken);
        if (release?.PublishedAtUtc is not null)
        {
            throw new ManagementConflictException(
                "Published releases cannot be changed.",
                currentRevision: release.Revision);
        }
        if (release is null || release.Revision != expectedRevision)
        {
            await ThrowDraftUpdateFailureAsync(db, id, expectedRevision, cancellationToken);
        }
        await DiscardDraftAsync(db, release!, timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        uploadManagement.RequestMaintenance();
    }

    private static async Task DiscardDraftAsync(DistributishDbContext db, ReleaseDraft release,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (release.ActiveUploadSessionId is { } uploadId)
        {
            var upload = await db.UploadSessions
                .SingleOrDefaultAsync(item => item.Id == uploadId, cancellationToken);
            if (upload is not null && UploadStatuses.IsActive(upload.Status))
            {
                upload.Status = UploadStatuses.Cancelled;
                upload.ErrorCode = "draftDiscarded";
                upload.ErrorMessage = "The release draft was discarded.";
                upload.UpdatedAtUtc = now;
            }
        }
        await db.ResourcePatches.Where(p => p.ReleaseId == release.Id).ExecuteDeleteAsync(cancellationToken);
        release.IsDiscarded = true;
        release.ActiveUploadSessionId = null;
        release.CurrentArtifactId = null;
        release.Revision++;
        release.UpdatedAtUtc = now;
    }

    public async Task<LogoContent> GetLogoAsync(string appId, CancellationToken cancellationToken = default)
    {
        appId = NormalizeIdentifier(appId, "App ID");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var storageKey = await db.Apps.AsNoTracking()
            .Where(app => app.Id == appId)
            .Select(app => app.LogoStorageKey)
            .SingleOrDefaultAsync(cancellationToken);
        var exists = storageKey is not null || await db.Apps.AnyAsync(app => app.Id == appId, cancellationToken);
        if (!exists)
        {
            throw new ManagementNotFoundException("App '{0}' was not found.", appId);
        }
        return await logoService.GetAsync(appId, storageKey, cancellationToken);
    }

    private async Task ThrowAppUpdateFailureAsync(
        string id,
        long expectedRevision,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var revision = await db.Apps.AsNoTracking()
            .Where(app => app.Id == id)
            .Select(app => (long?)app.Revision)
            .SingleOrDefaultAsync(cancellationToken);
        if (revision is null)
        {
            throw new ManagementNotFoundException("App '{0}' was not found.", id);
        }
        throw new ManagementConflictException(
            "The app changed after revision {0}.",
            [expectedRevision],
            currentRevision: revision);
    }

    private static async Task ThrowDraftUpdateFailureAsync(
        DistributishDbContext db,
        Guid id,
        long expectedRevision,
        CancellationToken cancellationToken)
    {
        var current = await db.Releases.AsNoTracking()
            .Where(release => release.Id == id && !release.IsDiscarded)
            .Select(release => new { release.Revision, release.PublishedAtUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (current is null)
        {
            throw new ManagementNotFoundException("Release '{0}' was not found.", id);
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

    private static AppView ToView(DistributionApp app) => new(
        app.Id,
        app.DisplayName,
        app.Revision,
        $"/api/v1/manage/apps/{Uri.EscapeDataString(app.Id)}/logo",
        app.Channels.Select(channel => channel.Id).OrderBy(id => id).ToArray(),
        app.IsPublicInStore, app.Description, ProjectDetails.SplitLinks(app.ProjectLinks));

    private static DraftView ToView(ReleaseDraft release) => new(
        release.Id,
        release.AppId,
        release.ChannelId,
        release.Platform,
        release.Architecture,
        release.DisplayVersion,
        release.Build,
        release.ReleaseNotes,
        release.Revision, ExternalUrl: release.ExternalUrl);

    private static string NormalizeIdentifier(string? value, string name)
    {
        value = value?.Trim().ToLowerInvariant();
        if (value is null || !IdentifierPattern().IsMatch(value))
        {
            throw new ManagementValidationException(
                "{0} must be 1-64 lowercase letters, numbers, or hyphens and cannot start or end with a hyphen.",
                name);
        }
        return value;
    }

    private static string RequireText(string? value, string name, int maxLength)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > maxLength)
        {
            throw new ManagementValidationException("{0} must contain 1-{1} characters.", name, maxLength);
        }
        return value;
    }

    private static string ValidateNotes(string? notes)
    {
        notes ??= string.Empty;
        if (notes.Length > 32_000)
        {
            throw new ManagementValidationException("Release notes must not exceed 32000 characters.");
        }
        return notes;
    }

    private static void ValidateBuild(long build)
    {
        if (build < 0)
        {
            throw new ManagementValidationException("Build must be a non-negative integer.");
        }
    }

    private static bool IsUniqueConstraint(Exception exception)
    {
        if (exception is SqliteException { SqliteErrorCode: 19 } sqliteException)
        {
            return sqliteException.SqliteExtendedErrorCode is 1555 or 2067;
        }
        return exception.InnerException is not null && IsUniqueConstraint(exception.InnerException);
    }

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$")]
    private static partial Regex IdentifierPattern();
}
