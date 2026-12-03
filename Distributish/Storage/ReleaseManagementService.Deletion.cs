using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public enum DeletionState { Draft, Published, Invalid }
public enum ResourceImpact { DraftSelectionRemoved, RemainsAvailable, BecomesInvalid }
public sealed record AffectedResource(Guid Id, long Version, string Runtime, long Revision, ResourceImpact Impact);
public sealed record DeletionReview(Guid Id, string AppId, string Channel, string Platform, string Architecture,
    string DisplayVersion, long Build, long? ResourceVersion, string? Runtime, long Revision, DeletionState State,
    bool LastInstaller, string? Upload, string? FullFile, IReadOnlyList<PatchView> Patches,
    IReadOnlyList<long> CompatibleBuilds, IReadOnlyList<AffectedResource> Resources)
{
    public string Fingerprint() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
}

public sealed partial class ReleaseManagementService
{
    public async Task<List<ReleaseHistoryEntry>> GetHistoryAsync(string appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = timeProvider.GetUtcNow().UtcTicks;
        return await db.ReleaseHistory.AsNoTracking().Where(h => h.AppId == appId && h.ExpiresUtcTicks > now)
            .OrderByDescending(h => h.ChangedUtcTicks).ThenBy(h => h.ReleaseId).ToListAsync(ct);
    }

    public async Task<DeletionReview> ReviewDeletionAsync(string appId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return (await InspectDeletionAsync(db, appId, id, timeProvider.GetUtcNow(), ct)).Review;
    }

    public async Task DeleteReleaseAsync(string appId, Guid id, string reviewedFingerprint,
        string? confirmation, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Reserve the SQLite writer before inspecting the target and its compatibility links.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = timeProvider.GetUtcNow();
        var (release, history, linked, review) = await InspectDeletionAsync(db, appId, id, now, ct);
        if (review.Fingerprint() != reviewedFingerprint)
            throw new ManagementConflictException("The release or its affected resources changed. Review the current impact.");
        var version = (release.ResourceVersion ?? release.Build).ToString(CultureInfo.InvariantCulture);
        if (review.State != DeletionState.Draft && confirmation?.Trim() != version)
            throw new ManagementValidationException("Enter the displayed version to confirm deletion.");

        if (review.State == DeletionState.Draft)
            await DiscardDraftAsync(db, release, now, ct);
        else if (history != null)
            history.Transition(ReleaseHistoryStatus.Deleted, now);
        else
        {
            db.ReleaseHistory.Add(ReleaseHistoryEntry.Retire(release, ReleaseHistoryStatus.Deleted, now));
            foreach (var item in linked)
            {
                if (item.Impact == ResourceImpact.BecomesInvalid)
                    db.ReleaseHistory.Add(ReleaseHistoryEntry.Retire(item.Release, ReleaseHistoryStatus.Invalid, now, release.Build));
                else
                {
                    item.Release.Revision++;
                    item.Release.UpdatedAtUtc = now;
                }
            }
            if (linked.Count > 0)
            {
                var resourceIds = linked.Select(item => item.Release.Id).ToArray();
                await db.CompatibleInstallers.Where(i => i.InstallerReleaseId == id && resourceIds.Contains(i.ResourceReleaseId))
                    .ExecuteDeleteAsync(ct);
            }
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        uploadManagement.RequestMaintenance();
    }

    private sealed record LinkedResource(ReleaseDraft Release, ResourceImpact Impact);
    private sealed record DeletionInspection(ReleaseDraft Release, ReleaseHistoryEntry? History,
        List<LinkedResource> Linked, DeletionReview Review);

    private static async Task<DeletionInspection> InspectDeletionAsync(DistributishDbContext db, string appId,
        Guid id, DateTimeOffset now, CancellationToken ct)
    {
        var release = await db.Releases.SingleOrDefaultAsync(r => r.Id == id && r.AppId == appId, ct);
        var history = release?.IsDiscarded == true
            ? await db.ReleaseHistory.SingleOrDefaultAsync(h => h.ReleaseId == id &&
                h.Status == ReleaseHistoryStatus.Invalid && h.ExpiresUtcTicks > now.UtcTicks, ct)
            : null;
        if (release == null || release.IsDiscarded && history == null)
            throw new ManagementNotFoundException("This release is no longer available for deletion.");

        var state = history != null ? DeletionState.Invalid :
            release.PublishedAtUtc == null ? DeletionState.Draft : DeletionState.Published;
        var view = await UploadManagementService.BuildDraftViewAsync(db, release, ct);
        var linked = new List<LinkedResource>();
        var lastInstaller = false;
        if (state == DeletionState.Published && release.ResourceVersion == null)
        {
            lastInstaller = !await db.InstallerReleasesForTarget(release)
                .AnyAsync(r => r.Id != id && r.PublishedAtUtc != null, ct);
            linked = await db.Releases.Where(r => !r.IsDiscarded && db.CompatibleInstallers.Any(i =>
                    i.ResourceReleaseId == r.Id && i.InstallerReleaseId == id))
                .OrderBy(r => r.ResourceVersion).ThenBy(r => r.Id)
                .Select(r => new LinkedResource(r, r.PublishedAtUtc == null ? ResourceImpact.DraftSelectionRemoved :
                    db.CompatibleInstallers.Any(i => i.ResourceReleaseId == r.Id && i.InstallerReleaseId != id)
                        ? ResourceImpact.RemainsAvailable : ResourceImpact.BecomesInvalid))
                .ToListAsync(ct);
        }
        var review = new DeletionReview(release.Id, release.AppId, release.ChannelId, release.Platform,
            release.Architecture, release.DisplayVersion, release.Build, release.ResourceVersion, release.RuntimeVersion,
            release.Revision, state, lastInstaller, view.ActiveUpload?.FileName, view.CurrentArtifact?.FileName,
            view.Patches ?? [],
            view.CompatibleInstallers?.Select(i => i.Build).ToArray() ?? [],
            linked.Select(item => new AffectedResource(item.Release.Id, item.Release.ResourceVersion!.Value,
                item.Release.RuntimeVersion!, item.Release.Revision, item.Impact)).ToArray());
        return new(release, history, linked, review);
    }
}
