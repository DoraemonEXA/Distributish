using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed partial class ReleaseManagementService
{
    public async Task<DraftView> CreateResourceDraftAsync(ResourceDraftRequest request, CancellationToken ct)
    {
        var app = NormalizeIdentifier(request.AppId, "App ID");
        var channel = NormalizeIdentifier(request.ChannelId, "Channel ID");
        var platform = NormalizeIdentifier(request.Platform, "Platform");
        var architecture = NormalizeIdentifier(request.Architecture, "Architecture");
        var runtime = RequireText(request.RuntimeVersion, "Runtime", 100);
        if (request.ResourceVersion <= 0)
            throw new ManagementValidationException("Resource version must be positive.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Channels.AnyAsync(c => c.AppId == app && c.Id == channel, ct))
            throw new ManagementNotFoundException("Channel '{0}' was not found.", $"{app}/{channel}");
        var now = timeProvider.GetUtcNow();
        var release = new ReleaseDraft
        {
            Id = Guid.NewGuid(), AppId = app, ChannelId = channel, Platform = platform,
            Architecture = architecture, RuntimeVersion = runtime, ResourceVersion = request.ResourceVersion,
            DisplayVersion = request.ResourceVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ReleaseNotes = ValidateNotes(request.ReleaseNotes), CreatedAtUtc = now, UpdatedAtUtc = now
        };
        db.Releases.Add(release);
        await db.SaveChangesAsync(ct);
        return await UploadManagementService.BuildDraftViewAsync(db, release, ct);
    }

    public async Task<DraftView> UpdateResourceDraftAsync(Guid id, UpdateResourceRequest request, CancellationToken ct = default)
    {
        if (request.ResourceVersion <= 0)
            throw new ManagementValidationException("Resource version must be positive.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var draft = await LoadResourceDraftAsync(db, id, ct);
        if (draft.Revision != request.ExpectedRevision)
            throw new ManagementConflictException("The release changed after revision {0}.", [request.ExpectedRevision],
                currentRevision: draft.Revision);
        if (draft.ResourceVersion != request.ResourceVersion && (draft.ActiveUploadSessionId != null ||
            await db.ResourcePatches.AnyAsync(p => p.ReleaseId == id, ct)))
            throw new ManagementConflictException("Finish the upload and remove patches before changing the target resource version.");
        draft.ResourceVersion = request.ResourceVersion;
        draft.DisplayVersion = request.ResourceVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        draft.ReleaseNotes = ValidateNotes(request.ReleaseNotes);
        draft.Revision++;
        draft.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return await GetDraftAsync(id, ct);
    }

    public async Task<IReadOnlyList<PublishedReleaseView>> PublishedResourcesAsync(string appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await (from r in db.Releases.AsNoTracking()
            join a in db.Artifacts.AsNoTracking() on r.CurrentArtifactId equals a.Id
            where r.AppId == appId && r.ResourceVersion != null && !r.IsDiscarded && r.PublishedAtUtc != null
            orderby r.ChannelId, r.PublicationOrder descending
            select PublishedReleaseView.From(r, a)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<InstallerOption>> GetInstallerOptionsAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var resource = await LoadResourceDraftAsync(db, id, ct);
        return await InstallerOptions(db, resource).ToListAsync(ct);
    }

    internal static IQueryable<InstallerOption> InstallerOptions(DistributishDbContext db, ReleaseDraft resource) =>
        db.InstallerReleasesForTarget(resource).Where(r => r.PublishedAtUtc != null)
            .OrderByDescending(r => r.Build).Select(r => new InstallerOption(r.Id, r.Build, r.DisplayVersion));

    public async Task<DraftView> SetInstallersAsync(Guid id, InstallerSelection request, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var resource = await LoadResourceDraftAsync(db, id, ct);
        if (request.ExpectedRevision != resource.Revision)
            throw new ManagementConflictException("The release changed after revision {0}.",
                [request.ExpectedRevision], currentRevision: resource.Revision);
        var ids = request.InstallerIds?.Distinct().ToArray()
            ?? throw new ManagementValidationException("Choose compatible installers.");
        if (ids.Length != 0 && resource.CurrentArtifactId == null)
            throw new ManagementConflictException("Upload the full resource pack to choose compatible installers.",
                currentRevision: resource.Revision);
        var eligible = await InstallerOptions(db, resource).ToListAsync(ct);
        var choices = eligible.Where(i => ids.Contains(i.Id)).ToArray();
        if (choices.Length != ids.Length)
            throw new ManagementConflictException("An installer is no longer available for this target: {0}.",
                [string.Join(", ", ids.Except(choices.Select(i => i.Id)))], currentRevision: resource.Revision);
        await db.CompatibleInstallers.Where(i => i.ResourceReleaseId == id).ExecuteDeleteAsync(ct);
        db.CompatibleInstallers.AddRange(choices.Select(i => new CompatibleInstaller
        {
            ResourceReleaseId = id, InstallerReleaseId = i.Id, Build = i.Build
        }));
        resource.Revision++;
        resource.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return await GetDraftAsync(id, ct);
    }

    public async Task RemovePatchAsync(Guid id, Guid artifactId, long expectedRevision, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var resource = await LoadResourceDraftAsync(db, id, ct);
        if (resource.Revision != expectedRevision || resource.ActiveUploadSessionId != null)
            throw new ManagementConflictException("Review the draft and finish any active upload first.",
                currentRevision: resource.Revision);
        var removed = await db.ResourcePatches.Where(p => p.ReleaseId == id && p.ArtifactId == artifactId)
            .ExecuteDeleteAsync(ct);
        if (removed == 0) throw new ManagementNotFoundException("Patch was not found.");
        resource.Revision++;
        resource.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        uploadManagement.RequestMaintenance();
    }

    private static async Task<ReleaseDraft> LoadResourceDraftAsync(DistributishDbContext db, Guid id, CancellationToken ct) =>
        await db.Releases.SingleOrDefaultAsync(r => r.Id == id && r.ResourceVersion != null
            && r.PublishedAtUtc == null && !r.IsDiscarded, ct)
        ?? throw new ManagementNotFoundException("Resource draft '{0}' was not found.", id);
}
