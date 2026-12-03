using System.Net;
using System.Net.Http.Json;
using Distributish.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Distributish.Tests;

public sealed partial class UploadTests
{
    [Fact]
    public async Task CompletedUploadRetriesAfterAnOccupiedLeaseWithoutAnotherRequest()
    {
        await using var host = WithoutAutomaticMaintenance();
        using var ci = Client(host);
        var draft = await CreateDraft(ci);
        var session = await Upload(ci, draft.Id, "completed"u8.ToArray());
        var sweepProbe = Path.Combine(root, "manifests", $"{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(sweepProbe, "{}");
        using var worker = ActivatorUtilities.CreateInstance<UploadFinalizationWorker>(
            host.Services, new UploadMaintenanceSignal());
        try
        {
            await using (await host.Services.GetRequiredService<UploadOperationLeases>().AcquireAsync(session.Id))
            {
                await worker.StartAsync(CancellationToken.None);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (File.Exists(sweepProbe)) await Task.Delay(25, timeout.Token);
                await AwaitState(ci, session, "verifying");
            }
            await AwaitState(ci, session, "ready");
            Assert.Equal(Digest("completed"u8.ToArray()), (await GetDraft(ci, draft.Id)).CurrentArtifact!.Sha256,
                ignoreCase: true);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ReplacementRetainsOldBytesUntilVerifiedAndReclaimsDetachedFiles()
    {
        await using var host = WithoutAutomaticMaintenance();
        using var ci = Client(host);
        var draft = await CreateDraft(ci);
        var original = "first installer"u8.ToArray();
        var newBytes = "other installer"u8.ToArray();

        var first = await Upload(ci, draft.Id, original);
        await RunMaintenance(host);
        await AwaitState(ci, first, "ready");
        var originalDraft = await GetDraft(ci, draft.Id);
        var oldPackage = Assert.IsType<ArtifactView>(originalDraft.CurrentArtifact);
        Assert.Equal(Digest(original), oldPackage.Sha256, ignoreCase: true);
        var oldPackagePath = Assert.Single(Directory.GetFiles(Path.Combine(root, "artifacts")));

        var replacement = await Reserve(ci, draft.Id, newBytes);
        await InitializeTus(ci, draft.Id, replacement, newBytes);
        var split = newBytes.Length / 2;
        using var partial = await Append(ci, replacement, 0, newBytes[..split]);
        Assert.Equal(HttpStatusCode.NoContent, partial.StatusCode);
        var activeDraft = await GetDraft(ci, draft.Id);
        using var blockedRemoval = await ci.DeleteAsync(
            $"{Api}/drafts/{draft.Id}/artifact?expectedRevision={activeDraft.Revision}");
        Assert.Equal(HttpStatusCode.Conflict, blockedRemoval.StatusCode);

        await RunMaintenance(host);
        Assert.Equal(oldPackage.Id, (await GetDraft(ci, draft.Id)).CurrentArtifact!.Id);
        Assert.True(File.Exists(oldPackagePath));
        Assert.Equal(split, await Offset(ci, replacement));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(root, "uploads"), replacement.Id + "*"));

        using var resumed = await Append(ci, replacement, split, newBytes[split..]);
        Assert.Equal(HttpStatusCode.NoContent, resumed.StatusCode);
        await RunMaintenance(host);
        await AwaitState(ci, replacement, "ready");
        var updated = await GetDraft(ci, draft.Id);
        Assert.NotEqual(oldPackage.Id, updated.CurrentArtifact!.Id);
        Assert.Equal(Digest(newBytes), updated.CurrentArtifact.Sha256, ignoreCase: true);
        using var stale = await ci.DeleteAsync($"{Api}/drafts/{draft.Id}/artifact?expectedRevision={originalDraft.Revision}");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var detached = await ci.DeleteAsync($"{Api}/drafts/{draft.Id}/artifact?expectedRevision={updated.Revision}");
        detached.EnsureSuccessStatusCode();
        var empty = await GetDraft(ci, draft.Id);
        Assert.Null(empty.CurrentArtifact);
        using var edit = await ci.PutAsJsonAsync($"{Api}/drafts/{draft.Id}", new UpdateDraftRequest("v2", 121, "new build", empty.Revision));
        edit.EnsureSuccessStatusCode();

        await RunMaintenance(host);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "artifacts")));
    }

    [Fact]
    public async Task ConcurrentReservationAndLateOperationsCannotCancelOrAttachTheNextFile()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        var draft = await CreateDraft(ci);
        var firstBytes = "first"u8.ToArray();
        var same = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Reserve(ci, draft.Id, firstBytes)));
        var first = Assert.Single(same.Distinct());
        await InitializeTus(ci, draft.Id, first, firstBytes);
        var nextBytes = "second"u8.ToArray();
        using var conflict = await ReserveRaw(ci, draft.Id, nextBytes.Length, Digest(nextBytes));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var cancelled = await ci.DeleteAsync(first.StatusPath);
        cancelled.EnsureSuccessStatusCode();
        var next = await Reserve(ci, draft.Id, nextBytes);
        Assert.NotEqual(first.Id, next.Id);
        await InitializeTus(ci, draft.Id, next, nextBytes);
        using var staleWrite = await Append(ci, first, 0, firstBytes);
        Assert.False(staleWrite.IsSuccessStatusCode);
        using var lateCancel = await ci.DeleteAsync(first.StatusPath);
        Assert.Equal(next.Id, (await GetDraft(ci, draft.Id)).ActiveUpload!.Id);
        var current = await GetDraft(ci, draft.Id);
        using var discarded = await ci.DeleteAsync($"{Api}/drafts/{draft.Id}?expectedRevision={current.Revision}");
        discarded.EnsureSuccessStatusCode();
        using var rejected = await Append(ci, next, 0, nextBytes);
        Assert.False(rejected.IsSuccessStatusCode);
        await RunMaintenance(host);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "artifacts")));
        Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync($"{Api}/drafts/{draft.Id}")).StatusCode);
    }

    [Fact]
    public async Task FullyReceivedFileRecoversOnceAfterMoveBeforeCommitAcrossRestart()
    {
        var bytes = "already durably received"u8.ToArray();
        Guid draftId;
        Session session;
        string finalPath;
        await using (var host = WithoutAutomaticMaintenance())
        using (var client = Client(host))
        {
            draftId = (await CreateDraft(client)).Id;
            session = await Upload(client, draftId, bytes);
            await AwaitState(client, session, "verifying");
            Assert.Null((await GetDraft(client, draftId)).CurrentArtifact);

            // Simulate losing the process exactly after the rename, before the attachment transaction.
            await using var db = await host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>().CreateDbContextAsync();
            var pending = await db.UploadSessions.SingleAsync(s => s.Id == session.Id);
            pending.FinalStorageKey ??= $"{Guid.NewGuid():N}.bin";
            await db.SaveChangesAsync();
            finalPath = Path.Combine(root, "artifacts", pending.FinalStorageKey);
            File.Move(Path.Combine(root, "uploads", session.Id), finalPath);
            Assert.Equal(bytes.Length, await Offset(client, session));
        }

        await using var restarted = new ManagementHost(root, CiKey);
        using var ci = Client(restarted);
        await AwaitState(ci, session, "ready");
        Assert.Equal(bytes.Length, await Offset(ci, session));
        await RunMaintenance(restarted);
        await RunMaintenance(restarted);
        var ready = await GetDraft(ci, draftId);
        Assert.Equal(Digest(bytes), ready.CurrentArtifact!.Sha256, ignoreCase: true);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(finalPath));
        await using var dbAfter = await restarted.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>().CreateDbContextAsync();
        Assert.Equal(1, await dbAfter.Artifacts.CountAsync(a => a.SourceUploadSessionId == session.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TemporaryStorageFailureRetriesOriginalBytesWithinTheDeadline(bool reachDeadline)
    {
        var clock = new UploadClock(DateTimeOffset.UtcNow);
        await using var host = WithoutAutomaticMaintenance(clock);
        using var ci = Client(host);
        var draft = await CreateDraft(ci);
        var originalBytes = "the currently installed package"u8.ToArray();
        var original = await Upload(ci, draft.Id, originalBytes);
        await RunMaintenance(host);
        await AwaitState(ci, original, UploadStatuses.Ready);
        var originalArtifact = Assert.IsType<ArtifactView>((await GetDraft(ci, draft.Id)).CurrentArtifact);
        var originalPath = Assert.Single(Directory.GetFiles(Path.Combine(root, "artifacts")));
        var bytes = "files survive a temporary disk error"u8.ToArray();
        var session = await Upload(ci, draft.Id, bytes);
        await AwaitState(ci, session, "verifying");
        var payload = Path.Combine(root, "uploads", session.Id);
        using (var unavailable = File.Open(payload, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await RunMaintenance(host);
            await AwaitState(ci, session, "waitingRetry");
            Assert.Equal(session.Id, (await GetDraft(ci, draft.Id)).ActiveUpload!.Id);
        }
        if (reachDeadline)
        {
            clock.Advance(TimeSpan.FromHours(24));
            await RunMaintenance(host);
            await AwaitState(ci, session, "expired");
            var afterExpiry = await GetDraft(ci, draft.Id);
            Assert.Equal(originalArtifact.Id, afterExpiry.CurrentArtifact!.Id);
            Assert.Equal(Digest(originalBytes), afterExpiry.CurrentArtifact.Sha256, ignoreCase: true);
            Assert.True(File.Exists(originalPath));
            Assert.False(File.Exists(payload));
        }
        else
        {
            await RunMaintenance(host);
            await AwaitState(ci, session, "ready");
            Assert.Equal(Digest(bytes), (await GetDraft(ci, draft.Id)).CurrentArtifact!.Sha256, ignoreCase: true);
        }
    }

    private ManagementHost WithoutAutomaticMaintenance(TimeProvider? clock = null) =>
        new(root, CiKey, timeProvider: clock, configureServices: services =>
        {
            var worker = services.Single(s => s.ServiceType == typeof(IHostedService)
                && s.ImplementationType == typeof(UploadFinalizationWorker));
            services.Remove(worker);
        });

    private static async Task<Session> Upload(HttpClient ci, Guid draftId, byte[] bytes)
    {
        var session = await Reserve(ci, draftId, bytes);
        await InitializeTus(ci, draftId, session, bytes);
        using var patched = await Append(ci, session, 0, bytes);
        Assert.Equal(HttpStatusCode.NoContent, patched.StatusCode);
        return session;
    }

    [Fact]
    public async Task DraftsKeepDistinctSameNameInstallersAndAFailedFirstUploadCanBeRetried()
    {
        await using var host = WithoutAutomaticMaintenance();
        using var ci = Client(host);
        var x64 = await CreateDraft(ci);
        using var created = await ci.PostAsJsonAsync($"{Api}/drafts",
            new CreateDraftRequest("demo", "stable", "windows", "arm64", "1.2", 120));
        created.EnsureSuccessStatusCode();
        var arm = (await created.Content.ReadFromJsonAsync<DraftView>())!;
        var firstBytes = "x64-full-installer"u8.ToArray();
        var armBytes = "arm-full-installer"u8.ToArray();
        var bad = await Reserve(ci, arm.Id, armBytes);
        await InitializeTus(ci, arm.Id, bad, armBytes);
        Assert.Equal(HttpStatusCode.NoContent, (await Append(ci, bad, 0, firstBytes)).StatusCode);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(root, "uploads"), bad.Id + "*"));
        await RunMaintenance(host);
        var failed = await GetDraft(ci, arm.Id);
        Assert.Null(failed.CurrentArtifact);
        Assert.Null(failed.ActiveUpload);
        Assert.Equal(UploadStatuses.Failed, failed.LastUpload!.Status);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "uploads"), bad.Id + "*"));

        await Upload(ci, x64.Id, firstBytes);
        await Upload(ci, arm.Id, armBytes);
        await RunMaintenance(host);
        var x64Package = (await GetDraft(ci, x64.Id)).CurrentArtifact!;
        var armPackage = (await GetDraft(ci, arm.Id)).CurrentArtifact!;
        Assert.Equal(x64Package.FileName, armPackage.FileName);
        Assert.NotEqual(x64Package.Id, armPackage.Id);
        var files = Directory.GetFiles(Path.Combine(root, "artifacts"));
        Assert.Equal(2, files.Length);
        var digests = files.Select(file => Digest(File.ReadAllBytes(file))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Digest(firstBytes), x64Package.Sha256, ignoreCase: true);
        Assert.Equal(Digest(armBytes), armPackage.Sha256, ignoreCase: true);
        Assert.Contains(x64Package.Sha256, digests);
        Assert.Contains(armPackage.Sha256, digests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardAndVerificationRespectTheCommittedDraftRevision(bool finishFirst)
    {
        await using var host = WithoutAutomaticMaintenance();
        using var ci = Client(host);
        var draft = await CreateDraft(ci);
        var session = await Upload(ci, draft.Id, "in final verification"u8.ToArray());
        var before = await GetDraft(ci, draft.Id);
        Assert.Equal(UploadStatuses.Verifying, before.ActiveUpload!.Status);
        if (finishFirst)
        {
            await RunMaintenance(host);
            await AwaitState(ci, session, UploadStatuses.Ready);
            using var lateCancel = await ci.DeleteAsync(session.StatusPath);
            lateCancel.EnsureSuccessStatusCode();
            var attached = await GetDraft(ci, draft.Id);
            Assert.NotNull(attached.CurrentArtifact);
            using var stale = await ci.DeleteAsync($"{Api}/drafts/{draft.Id}?expectedRevision={before.Revision}");
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            before = attached;
        }
        using var discard = await ci.DeleteAsync($"{Api}/drafts/{draft.Id}?expectedRevision={before.Revision}");
        discard.EnsureSuccessStatusCode();
        await RunMaintenance(host);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "artifacts")));
        Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync($"{Api}/drafts/{draft.Id}")).StatusCode);
    }

    private static async Task RunMaintenance(ManagementHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var worker = scope.ServiceProvider.GetRequiredService<UploadMaintenanceService>();
        await worker.RunOnceAsync(CancellationToken.None);
    }
}
