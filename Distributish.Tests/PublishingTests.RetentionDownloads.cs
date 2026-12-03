using System.Net;
using Distributish.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [Fact]
    public async Task OpenDownloadSurvivesRetentionCleanupWhileNewGetAndHeadReturnNotFound()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var anonymous = Anonymous(host);
        await CreateApp(ci);

        var retiredBytes = Enumerable.Range(0, 2 * 1024 * 1024 + 17)
            .Select(index => (byte)(index * 31))
            .ToArray();
        var retired = await PublishInstaller(ci, 120, retiredBytes);

        using var started = await anonymous.GetAsync(
            retired.DownloadUrl,
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.NotNull(started.Content.Headers.LastModified);
        Assert.Equal(retiredBytes.LongLength, started.Content.Headers.ContentLength);

        using (var headRequest = new HttpRequestMessage(HttpMethod.Head, retired.DownloadUrl))
        using (var head = await anonymous.SendAsync(headRequest))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal(started.Content.Headers.LastModified, head.Content.Headers.LastModified);
            Assert.Equal(retiredBytes.LongLength, head.Content.Headers.ContentLength);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        }

        for (var index = 0; index < 5; index++)
        {
            await PublishInstaller(ci, 121 + index, [(byte)index]);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(retired.DownloadUrl)).StatusCode);
        await RunMaintenance(host);

        Assert.Equal(retiredBytes, await started.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(retired.DownloadUrl)).StatusCode);
        using var retiredHeadRequest = new HttpRequestMessage(HttpMethod.Head, retired.DownloadUrl);
        using var retiredHead = await anonymous.SendAsync(retiredHeadRequest);
        Assert.Equal(HttpStatusCode.NotFound, retiredHead.StatusCode);
    }

    [Fact]
    public async Task LockedLegacyArtifactKeepsMetadataUntilTheNextCleanupPass()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var anonymous = Anonymous(host);
        await CreateApp(ci);

        var retired = await PublishInstaller(ci, 120, "locked legacy artifact"u8.ToArray());
        var retained = new List<PublishedRelease>();
        for (var index = 0; index < 5; index++)
        {
            retained.Add(await PublishInstaller(ci, 121 + index, [(byte)index]));
        }

        var factory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var storageKey = await db.Artifacts.Where(artifact => artifact.Id == retired.Artifact.Id)
            .Select(artifact => artifact.StorageKey).SingleAsync();
        var artifactPath = Path.Combine(root, "artifacts", storageKey);

        using (File.Open(artifactPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await RunMaintenance(host);
            // Windows denies deletion under this sharing mode. Unix can unlink the open file.
            if (OperatingSystem.IsWindows())
            {
                Assert.True(File.Exists(artifactPath));
                Assert.True(await db.Releases.AnyAsync(release => release.Id == retired.Id));
                Assert.True(await db.Artifacts.AnyAsync(artifact => artifact.Id == retired.Artifact.Id));
            }
        }

        await RunMaintenance(host);
        Assert.False(File.Exists(artifactPath));
        Assert.False(await db.Releases.AnyAsync(release => release.Id == retired.Id));
        Assert.False(await db.Artifacts.AnyAsync(artifact => artifact.Id == retired.Artifact.Id));
        foreach (var release in retained)
        {
            Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(release.DownloadUrl)).StatusCode);
        }
    }

    private static async Task<PublishedRelease> PublishInstaller(
        HttpClient ci, long build, byte[] bytes, string architecture = "x64", string channel = "stable")
    {
        var draft = await CreateDraft(ci, build, architecture, channel);
        await UploadReady(ci, draft.Id, bytes);
        return await Publish(ci, draft.Id, (await GetDraft(ci, draft.Id)).Revision);
    }
}
