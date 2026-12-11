using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Distributish.Tests;

public sealed partial class PublishingTests : IDisposable
{
    private const string Api = "/api/v1/manage";
    private const string CiKey = "disposable-publishing-test-key";
    private readonly string root = Directory.CreateTempSubdirectory("distributish-publishing-").FullName;

    [Fact]
    public async Task ReadyInstallerPublishesAtomicallyAndAppearsAtEveryPublicRoute()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var anonymous = Anonymous(host);
        await CreateApp(ci);
        var draft = await CreateDraft(ci, build: 120, notes: "First line\nFixed <Enter> on login");

        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/apps/demo")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/releases/{draft.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/api/v1/apps/demo/logo")).StatusCode);
        using (var missingFile = await PublishRaw(ci, draft.Id, draft.Revision))
            Assert.Equal(HttpStatusCode.Conflict, missingFile.StatusCode);

        var bytes = "the complete windows installer"u8.ToArray();
        var artifact = await UploadReady(ci, draft.Id, bytes);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/artifacts/{artifact.Id}/download")).StatusCode);

        var ready = await GetDraft(ci, draft.Id);
        var published = await Publish(ci, draft.Id, ready.Revision);
        Assert.Equal(draft.Id, published.Id);
        Assert.Equal("demo", published.AppId);
        Assert.Equal("stable", published.ChannelId);
        Assert.Equal("windows", published.Platform);
        Assert.Equal("x64", published.Architecture);
        Assert.Equal("1.2.0", published.DisplayVersion);
        Assert.Equal(120, published.Build);
        Assert.Equal("First line\nFixed <Enter> on login", published.ReleaseNotes);
        Assert.NotEqual(default, published.PublishedAtUtc);
        Assert.Equal(artifact, published.Artifact);
        Assert.Equal($"/releases/{draft.Id}", published.ReleaseUrl);
        Assert.Equal($"/api/v1/artifacts/{artifact.Id}/download", published.DownloadUrl);

        var home = await anonymous.GetStringAsync("/");
        Assert.Contains("Demo", home);
        var app = await anonymous.GetStringAsync("/apps/demo");
        Assert.Contains("1.2.0", app);
        Assert.Contains("windows", app, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("x64", app, StringComparison.OrdinalIgnoreCase);
        var release = await anonymous.GetStringAsync(published.ReleaseUrl);
        Assert.Contains("First line", release);
        Assert.Contains("Fixed &lt;Enter&gt; on login", release);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/v1/apps/demo/logo")).StatusCode);
    }

    [Fact]
    public async Task M2ReadyDraftMigratesWithoutBecomingPublicAndCanThenPublish()
    {
        var releaseId = Guid.NewGuid();
        var artifactId = Guid.NewGuid();
        var bytes = "installer created before the M3 migration"u8.ToArray();
        await SeedM2ReadyDraft(releaseId, artifactId, bytes);

        await using (var host = new ManagementHost(root, CiKey))
        using (var ci = Client(host))
        using (var anonymous = Anonymous(host))
        {
            var draft = await GetDraft(ci, releaseId);
            Assert.Equal(7, draft.Revision);
            Assert.Equal(artifactId, draft.CurrentArtifact!.Id);
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/releases/{releaseId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/artifacts/{artifactId}/download")).StatusCode);

            var published = await Publish(ci, releaseId, draft.Revision);
            Assert.Equal(releaseId, published.Id);
            Assert.Equal(artifactId, published.Artifact.Id);
        }

        await using var restarted = new ManagementHost(root, CiKey);
        using var publicClient = Anonymous(restarted);
        Assert.Equal(bytes, await publicClient.GetByteArrayAsync($"/api/v1/artifacts/{artifactId}/download"));
    }

    [Fact]
    public async Task ConcurrentPublishIsIdempotentAndPublishedContentIsFrozenAcrossRestart()
    {
        Guid releaseId;
        long staleRevision;
        PublishedRelease expected;
        await using (var host = new ManagementHost(root, CiKey))
        using (var first = Client(host))
        using (var second = Client(host))
        {
            var app = await CreateApp(first);
            var draft = await CreateDraft(first, build: 120, notes: "frozen notes");
            releaseId = draft.Id;
            staleRevision = draft.Revision;
            await UploadReady(first, draft.Id, "frozen installer"u8.ToArray());
            var ready = await GetDraft(first, draft.Id);

            var publishes = await Task.WhenAll(
                PublishRaw(first, draft.Id, ready.Revision),
                PublishRaw(second, draft.Id, ready.Revision));
            Assert.All(publishes, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
            var results = await Task.WhenAll(publishes.Select(Read<PublishedRelease>));
            expected = results[0];
            Assert.Equal(expected, results[1]);

            using var retry = await PublishRaw(first, draft.Id, staleRevision);
            Assert.Equal(expected, await Read<PublishedRelease>(retry));
            var publishedRevision = ready.Revision + 1;
            Assert.Equal(HttpStatusCode.Conflict, (await first.PutAsJsonAsync($"{Api}/drafts/{draft.Id}",
                new UpdateDraftRequest("changed", 121, "changed", publishedRevision))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await first.DeleteAsync($"{Api}/drafts/{draft.Id}?expectedRevision={publishedRevision}")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await first.DeleteAsync($"{Api}/drafts/{draft.Id}/artifact?expectedRevision={publishedRevision}")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await ReserveRaw(first, draft.Id, 120, "late.bin", [1])).StatusCode);

            var renamed = await Read<AppView>(await first.PutAsJsonAsync($"{Api}/apps/demo",
                new UpdateAppRequest("Renamed Demo", app.Revision)));
            Assert.Equal("Renamed Demo", renamed.DisplayName);
            using var anonymous = Anonymous(host);
            Assert.Contains("Renamed Demo", await anonymous.GetStringAsync($"/releases/{draft.Id}"));
        }

        await using var restarted = new ManagementHost(root, CiKey);
        using var ci = Client(restarted);
        using var afterRestart = await PublishRaw(ci, releaseId, 0);
        Assert.Equal(expected, await Read<PublishedRelease>(afterRestart));
    }

    [Fact]
    public async Task BuildOrderingHandlesBothCommitOrdersAndKeepsChannelsAndTargetsIndependent()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var setup = Client(host);
        await CreateApp(setup);
        await Read<AppView>(await setup.PostAsJsonAsync($"{Api}/apps/demo/channels", new CreateChannelRequest("beta")));
        var build120 = await CreateDraft(setup, build: 120);
        var build121 = await CreateDraft(setup, build: 121);
        await UploadReady(setup, build120.Id, "build 120"u8.ToArray());
        await UploadReady(setup, build121.Id, "build 121"u8.ToArray());
        build120 = await GetDraft(setup, build120.Id);
        build121 = await GetDraft(setup, build121.Id);
        var published120 = await Publish(setup, build120.Id, build120.Revision);
        var published121 = await Publish(setup, build121.Id, build121.Revision);
        Assert.Equal(120, published120.Build);
        Assert.Equal(121, published121.Build);
        Assert.Equal(published120, await Publish(setup, build120.Id, 0));

        var arm = await CreateDraft(setup, build: 120, architecture: "arm64");
        var beta = await CreateDraft(setup, build: 120, channel: "beta");
        await UploadReady(setup, arm.Id, "arm build 120"u8.ToArray());
        await UploadReady(setup, beta.Id, "beta build 120"u8.ToArray());
        arm = await GetDraft(setup, arm.Id);
        beta = await GetDraft(setup, beta.Id);
        Assert.Equal(120, (await Publish(setup, arm.Id, arm.Revision)).Build);
        Assert.Equal(120, (await Publish(setup, beta.Id, beta.Revision)).Build);

        var lateLinux120 = await CreateDraft(setup, build: 120, platform: "linux");
        var firstLinux121 = await CreateDraft(setup, build: 121, platform: "linux");
        await UploadReady(setup, lateLinux120.Id, "late linux 120"u8.ToArray());
        await UploadReady(setup, firstLinux121.Id, "first linux 121"u8.ToArray());
        lateLinux120 = await GetDraft(setup, lateLinux120.Id);
        firstLinux121 = await GetDraft(setup, firstLinux121.Id);
        var linux121 = await Publish(setup, firstLinux121.Id, firstLinux121.Revision);
        using var rejected = await PublishRaw(setup, lateLinux120.Id, lateLinux120.Revision);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(121, problem.GetProperty("highestPublishedBuild").GetInt64());
        Assert.Equal(linux121, await Publish(setup, firstLinux121.Id, 0));
        Assert.Equal(120, (await GetDraft(setup, lateLinux120.Id)).Build);
    }

    [Fact]
    public async Task ConcurrentDifferentBuildPublishSerializesAgainstTheTargetMaximum()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var setup = Client(host);
        await CreateApp(setup);
        var lower = await CreateDraft(setup, build: 120);
        var higher = await CreateDraft(setup, build: 121);
        await UploadReady(setup, lower.Id, "concurrent build 120"u8.ToArray());
        await UploadReady(setup, higher.Id, "concurrent build 121"u8.ToArray());
        lower = await GetDraft(setup, lower.Id);
        higher = await GetDraft(setup, higher.Id);

        using var lowerClient = Client(host);
        using var higherClient = Client(host);
        var responses = await Task.WhenAll(
            PublishRaw(lowerClient, lower.Id, lower.Revision),
            PublishRaw(higherClient, higher.Id, higher.Revision));

        Assert.Equal(HttpStatusCode.OK, responses[1].StatusCode);
        Assert.Contains(responses[0].StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        if (responses[0].StatusCode == HttpStatusCode.OK)
        {
            var publishedLower = await Read<PublishedRelease>(responses[0]);
            Assert.Equal(120, publishedLower.Build);
            Assert.Equal(publishedLower, await Publish(lowerClient, lower.Id, 0));
        }
        else
        {
            var problem = await responses[0].Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(121, problem.GetProperty("highestPublishedBuild").GetInt64());
            Assert.Equal(120, (await GetDraft(lowerClient, lower.Id)).Build);
        }
    }

    [Fact]
    public async Task ActiveReplacementBlocksPublishingButExpiredReplacementLeavesTheOldReadyInstallerPublishable()
    {
        var clock = new PublishingClock(DateTimeOffset.UtcNow);
        await using var host = new ManagementHost(root, CiKey, timeProvider: clock);
        using var ci = Client(host);
        await CreateApp(ci);
        var draft = await CreateDraft(ci, build: 120);
        var original = await UploadReady(ci, draft.Id, "ready before replacement"u8.ToArray());
        draft = await GetDraft(ci, draft.Id);
        using var reservation = await ReserveRaw(ci, draft.Id, draft.Build, "replacement.bin", "not uploaded"u8.ToArray());
        var active = await Read<UploadReservation>(reservation);
        var withReplacement = await GetDraft(ci, draft.Id);

        using (var blocked = await PublishRaw(ci, draft.Id, withReplacement.Revision))
            Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal(original.Id, (await GetDraft(ci, draft.Id)).CurrentArtifact!.Id);

        clock.Advance(TimeSpan.FromHours(24));
        using (var expiresDuringPublish = await PublishRaw(ci, draft.Id, withReplacement.Revision))
        {
            Assert.Equal(HttpStatusCode.Conflict, expiresDuringPublish.StatusCode);
            var problem = await expiresDuringPublish.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(problem.GetProperty("currentRevision").GetInt64() > withReplacement.Revision);
        }
        var expired = await GetDraft(ci, draft.Id);
        Assert.Null(expired.ActiveUpload);
        Assert.Equal(original.Id, expired.CurrentArtifact!.Id);
        var published = await Publish(ci, draft.Id, expired.Revision);
        Assert.Equal(original.Id, published.Artifact.Id);
        var status = await ci.GetFromJsonAsync<UploadStatus>($"{Api}/uploads/{active.Id}");
        Assert.Equal("expired", status!.Status);
    }

    [Fact]
    public async Task StaleFirstPublishCannotExposeOldFieldsAndPublishRacesWithEditAndDiscardAtomically()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var anonymous = Anonymous(host);
        await CreateApp(ci);

        var staleDraft = await CreateDraft(ci, build: 120, notes: "before edit");
        await UploadReady(ci, staleDraft.Id, "stale publish installer"u8.ToArray());
        staleDraft = await GetDraft(ci, staleDraft.Id);
        var edited = await Read<DraftView>(await ci.PutAsJsonAsync($"{Api}/drafts/{staleDraft.Id}",
            new UpdateDraftRequest("edited display", 120, "after edit", staleDraft.Revision)));
        using (var stalePublish = await PublishRaw(ci, staleDraft.Id, staleDraft.Revision))
        {
            Assert.Equal(HttpStatusCode.Conflict, stalePublish.StatusCode);
            var problem = await stalePublish.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(edited.Revision, problem.GetProperty("currentRevision").GetInt64());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/releases/{staleDraft.Id}")).StatusCode);
        var afterEdit = await Publish(ci, staleDraft.Id, edited.Revision);
        Assert.Equal("edited display", afterEdit.DisplayVersion);
        Assert.Equal("after edit", afterEdit.ReleaseNotes);

        var editRace = await CreateDraft(ci, build: 120, architecture: "arm64", notes: "race original");
        await UploadReady(ci, editRace.Id, "edit race installer"u8.ToArray());
        editRace = await GetDraft(ci, editRace.Id);
        using var publishClient = Client(host);
        using var editClient = Client(host);
        var editRaceResponses = await Task.WhenAll(
            PublishRaw(publishClient, editRace.Id, editRace.Revision),
            editClient.PutAsJsonAsync($"{Api}/drafts/{editRace.Id}",
                new UpdateDraftRequest("race edited", 120, "race edited notes", editRace.Revision)));
        Assert.True(
            editRaceResponses[0].StatusCode == HttpStatusCode.OK && editRaceResponses[1].StatusCode == HttpStatusCode.Conflict
            || editRaceResponses[0].StatusCode == HttpStatusCode.Conflict && editRaceResponses[1].StatusCode == HttpStatusCode.OK);
        if (editRaceResponses[0].StatusCode == HttpStatusCode.OK)
        {
            var published = await Read<PublishedRelease>(editRaceResponses[0]);
            Assert.Equal("race original", published.ReleaseNotes);
        }
        else
        {
            var latest = await GetDraft(ci, editRace.Id);
            var published = await Publish(ci, editRace.Id, latest.Revision);
            Assert.Equal("race edited notes", published.ReleaseNotes);
        }

        var discardRace = await CreateDraft(ci, build: 120, platform: "linux");
        await UploadReady(ci, discardRace.Id, "discard race installer"u8.ToArray());
        discardRace = await GetDraft(ci, discardRace.Id);
        using var discardClient = Client(host);
        var discardRaceResponses = await Task.WhenAll(
            PublishRaw(publishClient, discardRace.Id, discardRace.Revision),
            discardClient.DeleteAsync($"{Api}/drafts/{discardRace.Id}?expectedRevision={discardRace.Revision}"));
        Assert.True(
            discardRaceResponses[0].StatusCode == HttpStatusCode.OK && discardRaceResponses[1].StatusCode == HttpStatusCode.Conflict
            || discardRaceResponses[0].StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict
                && discardRaceResponses[1].StatusCode == HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task StorePrefersStableButAppHistoryKeepsBetaAndOlderBuildsWhileDraftTargetsStayHidden()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var anonymous = Anonymous(host);
        await CreateApp(ci);
        await Read<AppView>(await ci.PostAsJsonAsync($"{Api}/apps/demo/channels", new CreateChannelRequest("beta")));

        var stable120 = await CreateDraft(ci, 120, notes: "stable history");
        var stable121 = await CreateDraft(ci, 121, notes: "stable latest");
        var beta122 = await CreateDraft(ci, 122, channel: "beta", notes: "beta latest");
        foreach (var draft in new[] { stable120, stable121, beta122 })
            await UploadReady(ci, draft.Id, Encoding.UTF8.GetBytes($"installer {draft.Id}"));
        stable120 = await GetDraft(ci, stable120.Id);
        stable121 = await GetDraft(ci, stable121.Id);
        beta122 = await GetDraft(ci, beta122.Id);
        await Publish(ci, stable120.Id, stable120.Revision);
        await Publish(ci, stable121.Id, stable121.Revision);
        await Publish(ci, beta122.Id, beta122.Revision);

        var hiddenArm = await CreateDraft(ci, 121, architecture: "arm64", notes: "hidden arm draft");
        var hiddenArtifact = await UploadReady(ci, hiddenArm.Id, "unpublished arm bytes"u8.ToArray());
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/artifacts/{hiddenArtifact.Id}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/releases/{hiddenArm.Id}")).StatusCode);

        var home = await anonymous.GetStringAsync("/");
        Assert.Contains("stable latest", home);
        Assert.DoesNotContain("stable history", home);
        Assert.DoesNotContain("beta latest", home);
        Assert.DoesNotContain("hidden arm draft", home);

        var app = await anonymous.GetStringAsync("/apps/demo");
        var stableLatestPosition = app.IndexOf("stable latest", StringComparison.Ordinal);
        var stableHistoryPosition = app.IndexOf("stable history", StringComparison.Ordinal);
        var betaPosition = app.IndexOf("beta latest", StringComparison.Ordinal);
        Assert.True(stableLatestPosition >= 0);
        Assert.True(stableHistoryPosition > stableLatestPosition);
        Assert.True(betaPosition > stableHistoryPosition);
        Assert.DoesNotContain("hidden arm draft", app);
    }

    [Fact]
    public async Task DownloadVisibilityHeadRangesAndIfRangeUseThePublishedArtifactBytes()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var anonymous = Anonymous(host);
        await CreateApp(ci);
        var draft = await CreateDraft(ci, build: 120);
        var replaced = await UploadReady(ci, draft.Id, "superseded bytes"u8.ToArray());
        var bytes = Enumerable.Range(0, 3073).Select(index => (byte)(index * 31)).ToArray();
        var artifact = await UploadReady(ci, draft.Id, bytes);
        var download = $"/api/v1/artifacts/{artifact.Id}/download";

        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(download)).StatusCode);
        using (var hiddenHeadRequest = new HttpRequestMessage(HttpMethod.Head, download))
        using (var hiddenHead = await anonymous.SendAsync(hiddenHeadRequest))
            Assert.Equal(HttpStatusCode.NotFound, hiddenHead.StatusCode);
        using (var hiddenRange = await Range(anonymous, download, 0, 1))
            Assert.Equal(HttpStatusCode.NotFound, hiddenRange.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/artifacts/{replaced.Id}/download")).StatusCode);
        var ready = await GetDraft(ci, draft.Id);
        await Publish(ci, draft.Id, ready.Revision);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/artifacts/{replaced.Id}/download")).StatusCode);

        using var full = await anonymous.GetAsync(download);
        Assert.Equal(HttpStatusCode.OK, full.StatusCode);
        Assert.Equal(bytes, await full.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/octet-stream", full.Content.Headers.ContentType?.MediaType);
        Assert.Equal(bytes.Length, full.Content.Headers.ContentLength);
        Assert.Contains("setup.bin", full.Content.Headers.ContentDisposition!.ToString());
        Assert.Contains("bytes", full.Headers.AcceptRanges);
        var etag = Assert.IsType<EntityTagHeaderValue>(full.Headers.ETag);
        Assert.False(etag.IsWeak);
        Assert.Equal($"\"{Digest(bytes)}\"", etag.Tag, ignoreCase: true);

        using var headRequest = new HttpRequestMessage(HttpMethod.Head, download);
        using var head = await anonymous.SendAsync(headRequest);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(bytes.Length, head.Content.Headers.ContentLength);
        Assert.Equal(etag, head.Headers.ETag);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());

        using var first = await Range(anonymous, download, 0, 1023);
        Assert.Equal(HttpStatusCode.PartialContent, first.StatusCode);
        Assert.Equal(new ContentRangeHeaderValue(0, 1023, bytes.Length), first.Content.Headers.ContentRange);
        var firstBytes = await first.Content.ReadAsByteArrayAsync();
        Assert.Equal(bytes[..1024], firstBytes);

        using var rest = await Range(anonymous, download, 1024, null, etag);
        Assert.Equal(HttpStatusCode.PartialContent, rest.StatusCode);
        var restBytes = await rest.Content.ReadAsByteArrayAsync();
        Assert.Equal(bytes[1024..], restBytes);
        Assert.Equal(Digest(bytes), Digest([.. firstBytes, .. restBytes]));

        using var mismatch = await Range(anonymous, download, 1024, null, new EntityTagHeaderValue("\"other-content\""));
        Assert.Equal(HttpStatusCode.OK, mismatch.StatusCode);
        Assert.Equal(bytes, await mismatch.Content.ReadAsByteArrayAsync());
        using var unsatisfiable = await Range(anonymous, download, bytes.Length, null);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, unsatisfiable.StatusCode);
        Assert.Equal(new ContentRangeHeaderValue(bytes.Length), unsatisfiable.Content.Headers.ContentRange);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/artifacts/{Guid.NewGuid()}/download")).StatusCode);
    }

    [Fact]
    public async Task CleanupAndRestartPreserveDownloadsInsideRetentionWindowIncludingSameNamedHistory()
    {
        Guid oldArtifactId;
        Guid newArtifactId;
        var oldBytes = "old setup bytes"u8.ToArray();
        var newBytes = "new setup bytes with the same name"u8.ToArray();
        await using (var host = new ManagementHost(root, CiKey))
        using (var ci = Client(host))
        {
            await CreateApp(ci);
            var oldDraft = await CreateDraft(ci, build: 120);
            oldArtifactId = (await UploadReady(ci, oldDraft.Id, oldBytes)).Id;
            oldDraft = await GetDraft(ci, oldDraft.Id);
            await Publish(ci, oldDraft.Id, oldDraft.Revision);

            var newDraft = await CreateDraft(ci, build: 121);
            newArtifactId = (await UploadReady(ci, newDraft.Id, newBytes)).Id;
            newDraft = await GetDraft(ci, newDraft.Id);
            await Publish(ci, newDraft.Id, newDraft.Revision);
            await RunMaintenance(host);
            Assert.Equal(2, Directory.GetFiles(Path.Combine(root, "artifacts")).Length);
        }

        await using var restarted = new ManagementHost(root, CiKey);
        using var anonymous = Anonymous(restarted);
        Assert.Equal(oldBytes, await anonymous.GetByteArrayAsync($"/api/v1/artifacts/{oldArtifactId}/download"));
        Assert.Equal(newBytes, await anonymous.GetByteArrayAsync($"/api/v1/artifacts/{newArtifactId}/download"));
        await RunMaintenance(restarted);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(root, "artifacts")).Length);
    }

    [Fact]
    public async Task SixthPublicationRetiresTheOldestAcrossTargetsAndReclaimsItsFilesAndRows()
    {
        var clock = new PublishingClock(DateTimeOffset.UtcNow);
        var retained = new List<(PublishedRelease Release, byte[] Bytes)>();
        PublishedRelease retired;
        await using (var host = new ManagementHost(root, CiKey, timeProvider: clock))
        using (var ci = Client(host))
        using (var anonymous = Anonymous(host))
        {
            await CreateApp(ci);
            await Read<AppView>(await ci.PostAsJsonAsync(
                $"{Api}/apps/demo/channels", new CreateChannelRequest("beta")));
            byte[] betaBytes = [99];
            retained.Add((await PublishInstaller(ci, 120, betaBytes, channel: "beta"), betaBytes));

            var draft = await CreateDraft(ci, build: 120);
            await UploadReady(ci, draft.Id, "replaced installer"u8.ToArray());
            await UploadReady(ci, draft.Id, "published installer"u8.ToArray());
            retired = await Publish(ci, draft.Id, (await GetDraft(ci, draft.Id)).Revision);
            var factory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            var keys = await db.Artifacts.Where(item => item.ReleaseId == retired.Id)
                .Select(item => item.StorageKey).ToArrayAsync();
            var sessions = await db.UploadSessions.Where(item => item.ReleaseId == retired.Id)
                .Select(item => item.Id).ToArrayAsync();
            Assert.Equal(2, keys.Length);
            Assert.Equal(2, sessions.Length);
            // Simulate tus payloads left behind by an interrupted cleanup.
            foreach (var id in sessions)
                await File.WriteAllBytesAsync(Path.Combine(root, "uploads", id), [42]);

            var lowerBuild = await CreateDraft(ci, build: 119);
            await UploadReady(ci, lowerBuild.Id, "draft installer"u8.ToArray());
            for (var index = 0; index < 5; index++)
            {
                byte[] bytes = [(byte)index];
                retained.Add((await PublishInstaller(ci, 100 + index, bytes, architecture: "arm64"), bytes));
                if (index == 0)
                    Assert.Equal(retired, await Publish(ci, retired.Id, 0));
            }

            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(retired.ReleaseUrl)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(retired.DownloadUrl)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await PublishRaw(ci, retired.Id, 0)).StatusCode);
            foreach (var (release, bytes) in retained)
                Assert.Equal(bytes, await anonymous.GetByteArrayAsync(release.DownloadUrl));

            await RunMaintenance(host);
            await RunMaintenance(host);
            Assert.False(await db.Releases.AnyAsync(item => item.Id == retired.Id));
            Assert.False(await db.Artifacts.AnyAsync(item => item.ReleaseId == retired.Id));
            Assert.False(await db.UploadSessions.AnyAsync(item => item.ReleaseId == retired.Id));
            Assert.All(keys, key => Assert.False(File.Exists(Path.Combine(root, "artifacts", key))));
            Assert.All(sessions, id => Assert.Empty(Directory.GetFiles(Path.Combine(root, "uploads"), id + "*")));

            var ready = await GetDraft(ci, lowerBuild.Id);
            using var rejected = await PublishRaw(ci, ready.Id, ready.Revision);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(120, problem.GetProperty("highestPublishedBuild").GetInt64());
        }

        await using var restarted = new ManagementHost(root, CiKey, timeProvider: clock);
        using var afterRestart = Anonymous(restarted);
        foreach (var (release, bytes) in retained)
            Assert.Equal(bytes, await afterRestart.GetByteArrayAsync(release.DownloadUrl));
        Assert.Equal(HttpStatusCode.NotFound, (await afterRestart.GetAsync(retired.DownloadUrl)).StatusCode);
    }

    private static HttpClient Client(ManagementHost host)
    {
        var client = Anonymous(host);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CiKey);
        return client;
    }

    private static HttpClient Anonymous(ManagementHost host) =>
        host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    private static async Task<AppView> CreateApp(HttpClient client) =>
        await Read<AppView>(await client.PostAsJsonAsync($"{Api}/apps", new CreateAppRequest("demo", "Demo", IsPublicInStore: true)));

    private static async Task<DraftView> CreateDraft(
        HttpClient client,
        long build,
        string architecture = "x64",
        string channel = "stable",
        string platform = "windows",
        string? notes = null) =>
        await Read<DraftView>(await client.PostAsJsonAsync($"{Api}/drafts",
            new CreateDraftRequest("demo", channel, platform, architecture, $"1.2.{build - 120}", build, notes)));

    private static async Task<DraftView> GetDraft(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<DraftView>($"{Api}/drafts/{id}"))!;

    private static Task<HttpResponseMessage> PublishRaw(HttpClient client, Guid id, long expectedRevision) =>
        client.PostAsJsonAsync($"{Api}/drafts/{id}/publish", new { expectedRevision });

    private static async Task<PublishedRelease> Publish(HttpClient client, Guid id, long expectedRevision) =>
        await Read<PublishedRelease>(await PublishRaw(client, id, expectedRevision));

    private static async Task<ArtifactView> UploadReady(
        HttpClient client,
        Guid draftId,
        byte[] bytes,
        PatchSource? patch = null,
        string fileName = "setup.bin",
        Func<Task>? afterReservation = null)
    {
        var draft = await GetDraft(client, draftId);
        using var reserved = draft.ResourceVersion == null
            ? await ReserveRaw(client, draftId, draft.Build, fileName, bytes)
            : await client.PostAsJsonAsync($"{Api}/drafts/{draftId}/uploads",
                new CreateUploadRequest(fileName, bytes.Length, Digest(bytes), ResourceVersion: draft.ResourceVersion, Patch: patch));
        var session = await Read<UploadReservation>(reserved);
        if (afterReservation != null)
            await afterReservation();
        static string Field(string key, string value) => $"{key} {Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}";
        var metadata = string.Join(',',
            Field("sessionId", session.Id),
            Field("releaseId", draftId.ToString()),
            Field("filename", fileName),
            Field("sha256", Digest(bytes)));
        using (var create = await Tus(client, HttpMethod.Post, session.UploadUrl,
                   [("Upload-Length", bytes.Length.ToString(CultureInfo.InvariantCulture)), ("Upload-Metadata", metadata)]))
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using (var append = await Tus(client, HttpMethod.Patch, session.ResourceUrl,
                   [("Upload-Offset", "0")], bytes))
            Assert.Equal(HttpStatusCode.NoContent, append.StatusCode);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        UploadStatus? last = null;
        while (timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            last = await client.GetFromJsonAsync<UploadStatus>(session.StatusUrl);
            if (last!.Status == "ready")
                return Assert.IsType<ArtifactView>(last.Artifact);
            await Task.Delay(25);
        }
        throw new TimeoutException($"Upload {session.Id} did not become ready; last status was {last?.Status ?? "unknown"}.");
    }

    private static Task<HttpResponseMessage> ReserveRaw(HttpClient client, Guid draftId, long build, string fileName, byte[] bytes) =>
        client.PostAsJsonAsync($"{Api}/drafts/{draftId}/uploads",
            new { build, fileName, length = bytes.LongLength, sha256 = Digest(bytes) });

    private static async Task<HttpResponseMessage> Tus(
        HttpClient client,
        HttpMethod method,
        string path,
        (string Name, string Value)[] headers,
        byte[]? bytes = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Tus-Resumable", "1.0.0");
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);
        if (bytes is not null)
        {
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
        }
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> Range(
        HttpClient client,
        string path,
        long from,
        long? to,
        EntityTagHeaderValue? ifRange = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Range = new RangeHeaderValue(from, to);
        if (ifRange is not null)
            request.Headers.IfRange = new RangeConditionHeaderValue(ifRange);
        return await client.SendAsync(request);
    }

    private async Task SeedM2ReadyDraft(Guid releaseId, Guid artifactId, byte[] bytes)
    {
        Directory.CreateDirectory(Path.Combine(root, "artifacts"));
        const string storageKey = "m2-ready-installer.bin";
        await File.WriteAllBytesAsync(Path.Combine(root, "artifacts", storageKey), bytes);
        var databasePath = Path.Combine(root, "distributish.db");
        var options = new DbContextOptionsBuilder<DistributishDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
        await using (var db = new DistributishDbContext(options))
            await db.Database.MigrateAsync("20261203000000_AddM2Uploads");

        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Apps (Id, DisplayName, LogoStorageKey, Revision, CreatedAtUtc, UpdatedAtUtc)
            VALUES ('demo', 'Migrated Demo', NULL, 1, $now, $now);
            INSERT INTO Channels (AppId, Id, Revision, CreatedAtUtc)
            VALUES ('demo', 'stable', 1, $now);
            INSERT INTO Releases
                (Id, AppId, ChannelId, Platform, Architecture, DisplayVersion, Build, ReleaseNotes,
                 Revision, IsDiscarded, CreatedAtUtc, UpdatedAtUtc, ActiveUploadSessionId, CurrentArtifactId)
            VALUES ($releaseId, 'demo', 'stable', 'windows', 'x64', '1.2.0', 120, 'from M2',
                    7, 0, $now, $now, NULL, $artifactId);
            INSERT INTO Artifacts
                (Id, ReleaseId, SourceUploadSessionId, StorageKey, FileName, Length, Sha256, IsAvailable, CreatedAtUtc)
            VALUES ($artifactId, $releaseId, 'm2-source-session', $storageKey, 'setup.bin', $length, $sha256, 1, $now);
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        command.Parameters.AddWithValue("$releaseId", releaseId);
        command.Parameters.AddWithValue("$artifactId", artifactId);
        command.Parameters.AddWithValue("$storageKey", storageKey);
        command.Parameters.AddWithValue("$length", bytes.LongLength);
        command.Parameters.AddWithValue("$sha256", Digest(bytes));
        Assert.Equal(4, await command.ExecuteNonQueryAsync());
    }

    private static async Task RunMaintenance(ManagementHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<UploadMaintenanceService>()
            .RunOnceAsync(CancellationToken.None);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed record PublishedRelease(
        Guid Id,
        string AppId,
        string ChannelId,
        string Platform,
        string Architecture,
        string DisplayVersion,
        long Build,
        string ReleaseNotes,
        DateTimeOffset PublishedAtUtc,
        ArtifactView Artifact,
        string ReleaseUrl,
        string DownloadUrl);

    private sealed record UploadReservation(string Id, string UploadUrl)
    {
        public string ResourceUrl => $"{Api}/upload-content/{Id}";
        public string StatusUrl => $"{Api}/uploads/{Id}";
    }
    private sealed record UploadStatus(string Status, ArtifactView? Artifact);

    private sealed class PublishingClock(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan span) => Interlocked.Add(ref ticks, span.Ticks);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}
