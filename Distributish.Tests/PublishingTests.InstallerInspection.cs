using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.Data.Sqlite;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [Fact]
    public async Task ApkIsCorrectedOncePerAttachmentAndPublishedWithTheReviewedTarget()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var publicClient = Anonymous(host);
        await CreateApp(ci);
        var draft = await CreateDraft(ci, build: 120);
        var original = await UploadReady(ci, draft.Id, InstallerFixtures.Apk(), fileName: "game.apk");
        var ready = await GetDraft(ci, draft.Id);
        Assert.Equal(("android", "universal", 125L, "1.2.5"),
            (ready.Platform, ready.Architecture, ready.Build, ready.DisplayVersion));
        Assert.Equal(original.Id, ready.CurrentArtifact!.Id);

        var edited = await Read<DraftView>(await ci.PutAsJsonAsync($"{Api}/drafts/{draft.Id}",
            new UpdateDraftRequest("custom", 126, "my notes", ready.Revision, Platform: "android", Architecture: "arm64")));
        Assert.Equal(original.Id, edited.CurrentArtifact!.Id);
        using var retry = await ci.PostAsJsonAsync($"{Api}/drafts/{draft.Id}/inspect-artifact", new { expectedRevision = edited.Revision });
        Assert.True(retry.IsSuccessStatusCode || retry.StatusCode == HttpStatusCode.Conflict);
        var reloaded = await GetDraft(ci, draft.Id);
        Assert.Equal(("arm64", 126L, "custom"), (reloaded.Architecture, reloaded.Build, reloaded.DisplayVersion));

        var bytes = InstallerFixtures.Apk(128, "1.2.8");
        var replacement = await UploadReady(ci, draft.Id, bytes, fileName: "game.apk");
        var final = await GetDraft(ci, draft.Id);
        Assert.NotEqual(original.Id, replacement.Id);
        Assert.Equal(("android", "universal", 128L, "1.2.8", "my notes"),
            (final.Platform, final.Architecture, final.Build, final.DisplayVersion, final.ReleaseNotes));
        var published = await Publish(ci, draft.Id, final.Revision);
        var query = Updates.Replace("windows", "android").Replace("x64", "universal") + "120";
        var discovery = await publicClient.GetFromJsonAsync<JsonElement>(query);
        var manifest = await publicClient.GetFromJsonAsync<JsonElement>(discovery.GetProperty("manifest_url").GetString());
        Assert.Equal("android", manifest.GetProperty("platform").GetString());
        Assert.Equal("universal", manifest.GetProperty("architecture").GetString());
        Assert.Equal(128, manifest.GetProperty("build").GetInt64());
        Assert.Equal(Digest(bytes), manifest.GetProperty("full").GetProperty("sha256").GetString(), ignoreCase: true);
        Assert.Equal(bytes, await publicClient.GetByteArrayAsync(published.DownloadUrl));
        Assert.Equal("no_update", (await publicClient.GetFromJsonAsync<JsonElement>(Updates + "120")).GetProperty("status").GetString());
        using var publishedEdit = await ci.PutAsJsonAsync($"{Api}/drafts/{draft.Id}",
            new UpdateDraftRequest("custom", 129, "", final.Revision, Platform: "linux"));
        Assert.Equal(HttpStatusCode.Conflict, publishedEdit.StatusCode);
    }

    [Fact]
    public async Task VersionEditedDuringApkUploadTakesPrecedenceOverDetectedVersion()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        await CreateApp(ci);
        var draft = await CreateDraft(ci, 120);
        await UploadReady(ci, draft.Id, InstallerFixtures.Apk(), fileName: "game.apk", afterReservation: async () =>
        {
            var active = await GetDraft(ci, draft.Id);
            await Read<DraftView>(await ci.PutAsJsonAsync($"{Api}/drafts/{draft.Id}",
                new UpdateDraftRequest("December preview", active.Build, "Edited during upload", active.Revision)));
        });
        var ready = await GetDraft(ci, draft.Id);
        Assert.Equal(("android", 125L, "December preview", "Edited during upload"),
            (ready.Platform, ready.Build, ready.DisplayVersion, ready.ReleaseNotes));
    }

    [Fact]
    public async Task OccupiedDetectedTargetKeepsTheFileReadyAndReportsTheConflictingRelease()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        await CreateApp(ci);
        var existing = await CreateDraft(ci, 125, architecture: "universal", platform: "android");
        var draft = await CreateDraft(ci, 121);
        var artifact = await UploadReady(ci, draft.Id, InstallerFixtures.Apk(), fileName: "game.apk");
        var ready = await GetDraft(ci, draft.Id);
        Assert.Equal(("windows", "x64", 121L), (ready.Platform, ready.Architecture, ready.Build));
        Assert.Equal(artifact.Id, ready.CurrentArtifact!.Id);
        var stored = await ci.GetFromJsonAsync<JsonElement>($"{Api}/drafts/{draft.Id}");
        var inspection = stored.GetProperty("currentArtifact").GetProperty("inspection");
        Assert.Equal(existing.Id, inspection.GetProperty("conflictReleaseId").GetGuid());

        using var collision = await ci.PutAsJsonAsync($"{Api}/drafts/{draft.Id}",
            new UpdateDraftRequest("custom", 125, "", ready.Revision, Platform: "android", Architecture: "universal"));
        Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);
        var problem = await collision.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(existing.Id, problem.GetProperty("existingReleaseId").GetGuid());
        Assert.Equal(ready.Revision, (await GetDraft(ci, draft.Id)).Revision);
        var corrected = await Read<DraftView>(await ci.PutAsJsonAsync($"{Api}/drafts/{draft.Id}",
            new UpdateDraftRequest("custom", 126, "", ready.Revision, Platform: "android", Architecture: "universal")));
        Assert.Equal(artifact.Id, corrected.CurrentArtifact!.Id);
    }

    [Fact]
    public async Task LegacyApkCanBeInspectedInPlaceWithAnExplicitRevision()
    {
        var id = Guid.NewGuid();
        var artifactId = Guid.NewGuid();
        var bytes = InstallerFixtures.Apk();
        await SeedM2ReadyDraft(id, artifactId, bytes);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(root, "distributish.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Artifacts SET FileName = 'game.apk' WHERE Id = $id";
            command.Parameters.AddWithValue("$id", artifactId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        var old = await GetDraft(ci, id);
        Assert.Equal(("windows", 120L, 7L), (old.Platform, old.Build, old.Revision));
        using var stale = await ci.PostAsJsonAsync($"{Api}/drafts/{id}/inspect-artifact", new { expectedRevision = old.Revision - 1 });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var inspected = await Read<DraftView>(await ci.PostAsJsonAsync($"{Api}/drafts/{id}/inspect-artifact", new { expectedRevision = old.Revision }));
        Assert.Equal(("android", "universal", 125L, 8L), (inspected.Platform, inspected.Architecture, inspected.Build, inspected.Revision));
        Assert.Equal(artifactId, inspected.CurrentArtifact!.Id);
        Assert.Equal(old.CurrentArtifact!.Sha256, inspected.CurrentArtifact.Sha256);
    }
}
