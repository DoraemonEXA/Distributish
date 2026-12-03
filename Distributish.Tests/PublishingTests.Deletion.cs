using System.Net;
using System.Net.Http.Headers;
using Distributish.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [Fact]
    public async Task ManualDeletionRechecksImpactAndKeepsInvalidFilesPrivateUntilExpiry()
    {
        var clock = new PublishingClock(DateTimeOffset.UtcNow);
        Guid packId;
        string[] privateFiles;
        await using (var host = new ManagementHost(root, CiKey, timeProvider: clock))
        {
            using var ci = Client(host);
            using var anonymous = Anonymous(host);
            await CreateApp(ci);
            var first = await PublishInstaller(ci, 120);
            var last = await PublishInstaller(ci, 121);
            var pack = await NewResource(ci, 36);
            packId = pack.Id;
            var full = await UploadReady(ci, pack.Id, [36]);
            var patch = await UploadReady(ci, pack.Id, [17], new(35, Digest([35]), "vcdiff"));
            await Publish(ci, pack.Id, (await SelectInstallers(ci, pack.Id, first.Id, last.Id)).Revision);
            var manifestUrl = $"/api/v1/releases/{pack.Id}/manifest.json";
            var signatureUrl = $"/api/v1/releases/{pack.Id}/manifest.sig";
            var manifest = await anonymous.GetByteArrayAsync(manifestUrl);
            var signature = await anonymous.GetByteArrayAsync(signatureUrl);

            using var scope = host.Services.CreateScope();
            var releases = scope.ServiceProvider.GetRequiredService<ReleaseManagementService>();
            var firstReview = await releases.ReviewDeletionAsync("demo", first.Id);
            Assert.Equal(ResourceImpact.RemainsAvailable, Assert.Single(firstReview.Resources).Impact);
            var path = $"/admin/apps/demo/releases/{first.Id}/delete";
            foreach (var client in new[] { ci, anonymous })
            {
                using var denied = await client.PostAsync(path, new FormUrlEncodedContent(new Dictionary<string, string>
                    { ["reviewed"] = firstReview.Fingerprint(), ["confirmation"] = "120" }));
                Assert.True(denied.StatusCode == HttpStatusCode.Unauthorized ||
                    denied.Headers.Location?.AbsolutePath == "/admin/login");
            }
            await Assert.ThrowsAsync<ManagementNotFoundException>(() =>
                releases.DeleteReleaseAsync("other", first.Id, firstReview.Fingerprint(), "120"));
            await Assert.ThrowsAsync<ManagementValidationException>(() =>
                releases.DeleteReleaseAsync("demo", first.Id, firstReview.Fingerprint(), "121"));
            var draft = await NewResource(ci, 37);
            await UploadReady(ci, draft.Id, [37]);
            await SelectInstallers(ci, draft.Id, first.Id);
            await Assert.ThrowsAsync<ManagementConflictException>(() =>
                releases.DeleteReleaseAsync("demo", first.Id, firstReview.Fingerprint(), "120"));
            firstReview = await releases.ReviewDeletionAsync("demo", first.Id);
            Assert.Contains(firstReview.Resources, r => r.Id == draft.Id && r.Impact == ResourceImpact.DraftSelectionRemoved);
            await releases.DeleteReleaseAsync("demo", first.Id, firstReview.Fingerprint(), "120");
            Assert.Empty((await GetDraft(ci, draft.Id)).CompatibleInstallers!);
            Assert.Equal([121L], (await releases.ReviewDeletionAsync("demo", pack.Id)).CompatibleBuilds);
            Assert.Contains(pack.Id.ToString(), await anonymous.GetStringAsync(Updates + "121&runtime_version=R"));
            Assert.DoesNotContain(pack.Id.ToString(), await anonymous.GetStringAsync(Updates + "120&runtime_version=R"));
            Assert.Equal(manifest, await anonymous.GetByteArrayAsync(manifestUrl));
            Assert.Equal(signature, await anonymous.GetByteArrayAsync(signatureUrl));

            var dbFactory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync();
            var key = (await db.Releases.FindAsync(pack.Id))!.ManifestKey!.Value;
            var storage = host.Services.GetRequiredService<DataRootOptions>();
            privateFiles = (await db.Artifacts.Where(a => a.ReleaseId == pack.Id).Select(a => a.StorageKey).ToListAsync())
                .Select(file => Path.Combine(storage.ArtifactsPath, file)).Concat([Path.Combine(storage.ManifestsPath, $"{key:N}.json"),
                    Path.Combine(storage.ManifestsPath, $"{key:N}.sig")]).ToArray();
            var lastReview = await releases.ReviewDeletionAsync("demo", last.Id);
            Assert.True(lastReview.LastInstaller);
            Assert.Equal(ResourceImpact.BecomesInvalid, Assert.Single(lastReview.Resources).Impact);
            await releases.DeleteReleaseAsync("demo", last.Id, lastReview.Fingerprint(), "121");
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(Updates + "121&runtime_version=R")).StatusCode);
            foreach (var url in new[] { manifestUrl, signatureUrl, $"/api/v1/artifacts/{full.Id}/download", $"/api/v1/artifacts/{patch.Id}/download" })
                Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(url)).StatusCode);
            var download = $"/api/v1/artifacts/{full.Id}/download";
            using var range = new HttpRequestMessage(HttpMethod.Get, download);
            range.Headers.Range = new RangeHeaderValue(0, 0);
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.SendAsync(range)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.SendAsync(new(HttpMethod.Head, download))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await PublishRaw(ci, pack.Id, 0)).StatusCode);
            await RunMaintenance(host);
        }

        await using var restarted = new ManagementHost(root, CiKey, timeProvider: clock);
        using var restartScope = restarted.Services.CreateScope();
        var manager = restartScope.ServiceProvider.GetRequiredService<ReleaseManagementService>();
        clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromTicks(1));
        await RunMaintenance(restarted);
        var history = await manager.GetHistoryAsync("demo");
        Assert.Equal(3, history.Count);
        var invalid = Assert.Single(history, h => h.ReleaseId == packId);
        Assert.Equal(ReleaseHistoryStatus.Invalid, invalid.Status);
        Assert.Equal(121, invalid.DeletedBuild);
        Assert.All(privateFiles, file => Assert.True(File.Exists(file), file));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Empty(await manager.GetHistoryAsync("demo"));
        await Assert.ThrowsAsync<ManagementNotFoundException>(() => manager.ReviewDeletionAsync("demo", packId));
        await RunMaintenance(restarted);
        Assert.All(privateFiles, file => Assert.False(File.Exists(file), file));
    }

    [Fact]
    public async Task InvalidPacksSurviveNewPublicationsAndDirectDeletionPreservesVersionLimits()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        await CreateApp(ci);
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<ReleaseManagementService>();
        var installer = await PublishInstaller(ci, 10);
        var invalid = await PublishPack(1, installer.Id);
        await Delete(installer.Id, "10");
        var replacement = await PublishInstaller(ci, 11);
        DraftView? latest = null;
        for (var version = 1; version <= 6; version++)
            latest = await PublishPack(version, replacement.Id);
        await RunMaintenance(host);
        var history = await manager.GetHistoryAsync("demo");
        Assert.Contains(history, h => h.ReleaseId == invalid.Id && h.Status == ReleaseHistoryStatus.Invalid);
        var stale = Assert.Single(history, h => h.Status == ReleaseHistoryStatus.Stale);
        Assert.Equal(1, stale.ResourceVersion);
        Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync($"/api/v1/releases/{stale.ReleaseId}/manifest.json")).StatusCode);
        await Assert.ThrowsAsync<ManagementNotFoundException>(() => manager.ReviewDeletionAsync("demo", stale.ReleaseId));
        await Delete(latest!.Id, "6");
        Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync($"/api/v1/releases/{latest.Id}/manifest.json")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ci.GetAsync($"/releases/{replacement.Id}")).StatusCode);
        var reuse = await NewResource(ci, 6);
        await UploadReady(ci, reuse.Id, [6]);
        var selected = await SelectInstallers(ci, reuse.Id, replacement.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await PublishRaw(ci, reuse.Id, selected.Revision)).StatusCode);

        async Task<DraftView> PublishPack(long version, Guid build)
        {
            var draft = await NewResource(ci, version);
            await UploadReady(ci, draft.Id, [(byte)version]);
            await Publish(ci, draft.Id, (await SelectInstallers(ci, draft.Id, build)).Revision);
            return draft;
        }

        async Task Delete(Guid id, string confirmation)
        {
            var review = await manager.ReviewDeletionAsync("demo", id);
            await manager.DeleteReleaseAsync("demo", id, review.Fingerprint(), confirmation);
        }
    }

    [Fact]
    public async Task DeletingInvalidResourceStartsNewHistoryPeriodAndReclaimsFiles()
    {
        var clock = new PublishingClock(DateTimeOffset.UtcNow);
        await using var host = new ManagementHost(root, CiKey, timeProvider: clock);
        using var ci = Client(host);
        await CreateApp(ci);
        var installer = await PublishInstaller(ci, 1);
        var pack = await NewResource(ci, 1);
        await UploadReady(ci, pack.Id, [1]);
        await Publish(ci, pack.Id, (await SelectInstallers(ci, pack.Id, installer.Id)).Revision);
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<ReleaseManagementService>();
        await Delete(installer.Id, "1");
        clock.Advance(TimeSpan.FromDays(6));
        var invalid = await manager.ReviewDeletionAsync("demo", pack.Id);
        Assert.Equal(DeletionState.Invalid, invalid.State);
        await Delete(pack.Id, "1");
        await RunMaintenance(host);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "artifacts")));
        clock.Advance(TimeSpan.FromDays(1));
        var entry = Assert.Single(await manager.GetHistoryAsync("demo"));
        Assert.Equal(pack.Id, entry.ReleaseId);
        Assert.Equal(ReleaseHistoryStatus.Deleted, entry.Status);
        Assert.Equal(clock.GetUtcNow().AddDays(6).UtcTicks, entry.ExpiresUtcTicks);

        var draft = await CreateDraft(ci, 2);
        await ReserveRaw(ci, draft.Id, 2, "upload.bin", [1, 2]);
        var draftReview = await manager.ReviewDeletionAsync("demo", draft.Id);
        Assert.Equal("upload.bin", draftReview.Upload);
        await Delete(draft.Id, null);
        Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync($"{Api}/drafts/{draft.Id}")).StatusCode);
        Assert.Single(await manager.GetHistoryAsync("demo"));

        async Task Delete(Guid id, string? number)
        {
            var review = await manager.ReviewDeletionAsync("demo", id);
            await manager.DeleteReleaseAsync("demo", id, review.Fingerprint(), number);
        }
    }
}
