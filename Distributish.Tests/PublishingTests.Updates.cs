using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    private const string Updates = "/api/v1/apps/demo/updates?channel=stable&platform=windows&architecture=x64&build=";

    private static async Task<DraftView> NewResource(HttpClient ci, long version) =>
        await Read<DraftView>(await ci.PostAsJsonAsync($"{Api}/resource-drafts",
            new ResourceDraftRequest("demo", "stable", "windows", "x64", version, "R")));

    private static async Task<DraftView> SelectInstallers(HttpClient ci, Guid resource, params Guid[] installers)
    {
        var draft = await GetDraft(ci, resource);
        return await Read<DraftView>(await ci.PutAsJsonAsync($"{Api}/drafts/{resource}/installers",
            new InstallerSelection(draft.Revision, installers)));
    }

    private static async Task<DraftView> PublishInstaller(HttpClient ci, long build, string arch = "x64")
    {
        var draft = await CreateDraft(ci, build, architecture: arch);
        await UploadReady(ci, draft.Id, [(byte)build]);
        await Publish(ci, draft.Id, (await GetDraft(ci, draft.Id)).Revision);
        return draft;
    }

    [Fact]
    public async Task SignedDiscoveryIsExactAndOneManifestCoversAllSelectedInstallers()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var client = Anonymous(host);
        await CreateApp(ci);
        var resource = await NewResource(ci, 36);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Updates + "120")).StatusCode);
        var first = await PublishInstaller(ci, 120);
        var second = await PublishInstaller(ci, 121);
        var arm = await PublishInstaller(ci, 121, "arm64");
        await Read<AppView>(await ci.PostAsJsonAsync($"{Api}/apps/demo/channels", new CreateChannelRequest("beta")));
        var beta = await CreateDraft(ci, 122, channel: "beta");
        await UploadReady(ci, beta.Id, [122]);
        await Publish(ci, beta.Id, (await GetDraft(ci, beta.Id)).Revision);
        var options = await ci.GetFromJsonAsync<InstallerOption[]>($"{Api}/drafts/{resource.Id}/installers");
        Assert.Equal([second.Id, first.Id], options!.Select(i => i.Id));
        Assert.Equal(HttpStatusCode.Conflict, (await PublishRaw(ci, resource.Id, resource.Revision)).StatusCode);
        using (var wrong = await ci.PutAsJsonAsync($"{Api}/drafts/{resource.Id}/installers",
                   new InstallerSelection(resource.Revision, [arm.Id])))
            Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        var full = await UploadReady(ci, resource.Id, "full version 36"u8.ToArray());
        var source = new PatchSource(35, Digest("resource 35"u8.ToArray()), "vcdiff");
        foreach (var bad in new[] {
            new CreateUploadRequest("patch", 1, source.SourceSha256, ResourceVersion: 36, Patch: source with { SourceVersion = 36 }),
            new CreateUploadRequest("patch", 1, source.SourceSha256, ResourceVersion: 36, Patch: source with { SourceVersion = 37 }),
            new CreateUploadRequest("full", (1L << 32) + 1, source.SourceSha256, ResourceVersion: 36),
            new CreateUploadRequest("patch", (1L << 32) + 1, source.SourceSha256, ResourceVersion: 36, Patch: source) })
            Assert.Equal(HttpStatusCode.BadRequest, (await ci.PostAsJsonAsync($"{Api}/drafts/{resource.Id}/uploads", bad)).StatusCode);
        var patch = await UploadReady(ci, resource.Id, "opaque build-tool output"u8.ToArray(), source);
        var ready = await GetDraft(ci, resource.Id);
        Assert.Equal(full.Id, ready.CurrentArtifact!.Id);
        Assert.Equal(patch.Id, Assert.Single(ready.Patches!).Artifact.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await PublishRaw(ci, resource.Id, ready.Revision)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/artifacts/{patch.Id}/download")).StatusCode);
        ready = await SelectInstallers(ci, resource.Id, first.Id, second.Id);
        await Publish(ci, resource.Id, ready.Revision);
        await RunMaintenance(host);
        string query = Updates + "121&runtime_version=R&resource_version=35";
        var found = await client.GetFromJsonAsync<JsonElement>(query);
        var url = found.GetProperty("manifest_url").GetString()!;
        var raw = await client.GetByteArrayAsync(url);
        var signature = await client.GetByteArrayAsync(found.GetProperty("signature_url").GetString());
        Assert.Equal(64, signature.Length);
        using var key = ECDsa.Create();
        key.ImportFromPem(await File.ReadAllTextAsync(Path.Combine(root, "test-signing.pem")));
        Assert.True(key.VerifyData(raw, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        var manifest = JsonSerializer.Deserialize<JsonElement>(raw);
        Assert.Equal("resource", manifest.GetProperty("kind").GetString());
        Assert.Equal([120L, 121L], manifest.GetProperty("compatible_installers").EnumerateArray().Select(i => i.GetProperty("build").GetInt64()));
        var entry = Assert.Single(manifest.GetProperty("patches").EnumerateArray());
        Assert.Equal(source.SourceSha256, entry.GetProperty("source_sha256").GetString(), ignoreCase: true);
        Assert.Equal("opaque build-tool output"u8.ToArray(), await client.GetByteArrayAsync(entry.GetProperty("file").GetProperty("url").GetString()));
        Assert.Equal(full.Id, manifest.GetProperty("full").GetProperty("id").GetGuid());
        Assert.Equal(found.ToString(), (await client.GetFromJsonAsync<JsonElement>(Updates + "121&runtime_version=R")).ToString());
        foreach (var suffix in new[] { "121", "121&runtime_version=r", "121&runtime_version=R&resource_version=36", "122&runtime_version=R" })
            Assert.Equal("no_update", (await client.GetFromJsonAsync<JsonElement>(Updates + suffix)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Updates + "121&resource_version=35")).StatusCode);
        var installer = await client.GetFromJsonAsync<JsonElement>(Updates + "120&runtime_version=R");
        Assert.Contains(second.Id.ToString(), installer.GetProperty("manifest_url").GetString());
        foreach (var path in new[] { Updates.Replace("x64", "x86"), Updates.Replace("windows", "linux") })
            Assert.Equal("{\"status\":\"no_update\"}", await client.GetStringAsync(path + "120"));
        Assert.Contains(beta.Id.ToString(), await client.GetStringAsync(Updates.Replace("stable", "beta") + "121"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/releases/{resource.Id}")).StatusCode);
        foreach (var page in new[] { "/", "/apps/demo", $"/releases/{second.Id}" })
        {
            var storefront = await client.GetStringAsync(page);
            Assert.DoesNotContain(resource.Id.ToString(), storefront);
            Assert.DoesNotContain(full.Id.ToString(), storefront);
            Assert.DoesNotContain(patch.Id.ToString(), storefront);
        }
        var doc = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        var operation = doc.GetProperty("paths").GetProperty("/api/v1/apps/{id}/updates").GetProperty("get");
        Assert.Empty(operation.GetProperty("security").EnumerateArray());
        Assert.Equal(3, operation.GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("examples").EnumerateObject().Count());
    }

    [Fact]
    public async Task VersionConflictRollsBackEveryWatermarkAndResourceUrlsRetireTogether()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        await CreateApp(ci);
        var a = await PublishInstaller(ci, 120);
        var b = await PublishInstaller(ci, 121);
        var high = await NewResource(ci, 36);
        var full = await UploadReady(ci, high.Id, [36]);
        var patch = await UploadReady(ci, high.Id, [35, 36], new PatchSource(35, Digest([35]), "vcdiff"));
        await Publish(ci, high.Id, (await SelectInstallers(ci, high.Id, b.Id)).Revision);
        var lower = await NewResource(ci, 35);
        await UploadReady(ci, lower.Id, [35]);
        var review = await SelectInstallers(ci, lower.Id, a.Id, b.Id);
        var conflict = await PublishRaw(ci, lower.Id, review.Revision);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains(b.Id.ToString(), await conflict.Content.ReadAsStringAsync());
        Assert.Equal(review.Revision, (await GetDraft(ci, lower.Id)).Revision);
        await Publish(ci, lower.Id, (await SelectInstallers(ci, lower.Id, a.Id)).Revision);
        var arm = new List<DraftView>();
        for (var build = 1; build <= 5; build++)
            arm.Add(await PublishInstaller(ci, build, "arm64"));
        await RunMaintenance(host);
        string[] urls = [$"/api/v1/releases/{high.Id}/manifest.json", $"/api/v1/releases/{high.Id}/manifest.sig",
            $"/api/v1/artifacts/{full.Id}/download", $"/api/v1/artifacts/{patch.Id}/download"];
        Assert.Contains(high.Id.ToString(), await ci.GetStringAsync(Updates + "121&runtime_version=R"));
        foreach (var url in urls)
            Assert.Equal(HttpStatusCode.OK, (await ci.GetAsync(url)).StatusCode);
        for (var version = 1; version <= 4; version++)
        {
            var release = await Read<DraftView>(await ci.PostAsJsonAsync($"{Api}/resource-drafts",
                new ResourceDraftRequest("demo", "stable", "windows", "arm64", version, "R")));
            await UploadReady(ci, release.Id, [(byte)version]);
            await Publish(ci, release.Id, (await SelectInstallers(ci, release.Id, arm[0].Id, arm[1].Id)).Revision);
        }
        await RunMaintenance(host);
        foreach (var url in urls)
            Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync(url)).StatusCode);
        foreach (var installer in arm)
        {
            var retained = await Publish(ci, installer.Id, 0);
            Assert.Equal(new byte[] { (byte)installer.Build }, await ci.GetByteArrayAsync(retained.DownloadUrl));
        }
    }

    [Fact]
    public async Task ResourceWindowOutlivesInstallerAndStaleSelectionsFailTogether()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        await CreateApp(ci);
        var old = await PublishInstaller(ci, 120);
        var newer = await PublishInstaller(ci, 121);
        var first = await NewResource(ci, 35);
        await UploadReady(ci, first.Id, [35]);
        await Publish(ci, first.Id, (await SelectInstallers(ci, first.Id, old.Id, newer.Id)).Revision);
        var stale = await NewResource(ci, 36);
        await UploadReady(ci, stale.Id, [36]);
        var selected = await SelectInstallers(ci, stale.Id, old.Id, newer.Id);
        for (int i = 1; i <= 4; i++) await PublishInstaller(ci, i, "arm64");
        using var conflict = await PublishRaw(ci, stale.Id, selected.Revision);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains(old.Id.ToString(), await conflict.Content.ReadAsStringAsync());
        Assert.Equal(2, (await GetDraft(ci, stale.Id)).CompatibleInstallers!.Count);
        await Publish(ci, stale.Id, (await SelectInstallers(ci, stale.Id, newer.Id)).Revision);
        for (var version = 37; version <= 40; version++)
        {
            var resource = await NewResource(ci, version);
            await UploadReady(ci, resource.Id, [(byte)version]);
            await Publish(ci, resource.Id, (await SelectInstallers(ci, resource.Id, newer.Id)).Revision);
        }
        await RunMaintenance(host);
        Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync($"/api/v1/releases/{first.Id}/manifest.sig")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ci.GetAsync($"/releases/{newer.Id}")).StatusCode);
        var late = await NewResource(ci, 35);
        await UploadReady(ci, late.Id, [35]);
        Assert.Equal(HttpStatusCode.Conflict, (await PublishRaw(ci, late.Id, (await SelectInstallers(ci, late.Id, newer.Id)).Revision)).StatusCode);
        await PublishInstaller(ci, 5, "arm64");
        await RunMaintenance(host);
        Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync($"/releases/{newer.Id}")).StatusCode);
        Assert.Equal("update", (await ci.GetFromJsonAsync<JsonElement>(Updates + "121&runtime_version=R")).GetProperty("status").GetString());
        using var scope = host.Services.CreateScope();
        var history = await scope.ServiceProvider.GetRequiredService<ReleaseManagementService>().GetHistoryAsync("demo");
        foreach (var id in new[] { old.Id, newer.Id, first.Id })
            Assert.Contains(history, h => h.ReleaseId == id && h.Status == ReleaseHistoryStatus.Stale);
    }

    [Fact]
    public async Task FailedCommitLeavesSignedFilesPrivateAndRetryUsesOnlyTheCommittedManifest()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        await CreateApp(ci);
        var installer = await PublishInstaller(ci, 121);
        var draft = await NewResource(ci, 36);
        var full = await UploadReady(ci, draft.Id, [36]);
        var ready = await SelectInstallers(ci, draft.Id, installer.Id);
        var factory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_publication BEFORE UPDATE OF PublishedAtUtc ON Releases
            WHEN NEW.ResourceVersion IS NOT NULL AND NEW.PublishedAtUtc IS NOT NULL
            BEGIN SELECT RAISE(ABORT, 'injected commit failure'); END;
            """);
        using var scope = host.Services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<PublicationService>();
        await Assert.ThrowsAsync<DbUpdateException>(() => publisher.PublishAsync(draft.Id, ready.Revision));
        var dir = Path.Combine(root, "manifests");
        Assert.Equal(4, Directory.GetFiles(dir).Length);
        var url = $"/api/v1/releases/{draft.Id}/manifest.sig";
        Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ci.GetAsync($"/api/v1/artifacts/{full.Id}/download")).StatusCode);
        Assert.Empty(await db.ResourceWatermarks.ToListAsync());
        Assert.Equal(ready.Revision, (await GetDraft(ci, draft.Id)).Revision);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_publication");
        await Publish(ci, draft.Id, ready.Revision);
        var committed = await ci.GetByteArrayAsync(url);
        await Publish(ci, draft.Id, ready.Revision);
        await RunMaintenance(host);
        Assert.Equal(4, Directory.GetFiles(dir).Length);
        Assert.Equal(committed, await ci.GetByteArrayAsync(url));
    }

    [Fact]
    public async Task LegacyInstallerIsSignedOnceAndKeyLossOnlyBlocksNewPublications()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        await CreateApp(ci);
        var old = await PublishInstaller(ci, 120);
        var path = Path.Combine(root, "test-signing.pem");
        host.SetConfiguration("Distributish:SigningKeyPath", "");
        var factory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
            await db.Releases.Where(r => r.Id == old.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.ManifestKey, (Guid?)null));
        var next = await CreateDraft(ci, 121);
        await UploadReady(ci, next.Id, [121]);
        var revision = (await GetDraft(ci, next.Id)).Revision;
        Assert.Equal(HttpStatusCode.Conflict, (await PublishRaw(ci, next.Id, revision)).StatusCode);
        Assert.Equal("no_update", (await ci.GetFromJsonAsync<JsonElement>(Updates + "119")).GetProperty("status").GetString());
        host.SetConfiguration("Distributish:SigningKeyPath", path);
        await RunMaintenance(host);
        var url = $"/api/v1/releases/{old.Id}/manifest.sig";
        var signature = await ci.GetByteArrayAsync(url);
        await RunMaintenance(host);
        host.SetConfiguration("Distributish:SigningKeyPath", "");
        Assert.Equal(signature, await ci.GetByteArrayAsync(url));
        Assert.Equal("update", (await ci.GetFromJsonAsync<JsonElement>(Updates + "119")).GetProperty("status").GetString());
        host.SetConfiguration("Distributish:SigningKeyPath", path);
        await Publish(ci, next.Id, revision);
        using var key = ECDsa.Create();
        key.ImportFromPem(await File.ReadAllTextAsync(path));
        var newManifest = await ci.GetByteArrayAsync($"/api/v1/releases/{next.Id}/manifest.json");
        var newSignature = await ci.GetByteArrayAsync($"/api/v1/releases/{next.Id}/manifest.sig");
        Assert.True(key.VerifyData(newManifest, newSignature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }
}
