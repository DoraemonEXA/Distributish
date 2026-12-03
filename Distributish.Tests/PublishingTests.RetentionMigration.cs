using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [Fact]
    public async Task M3UpgradeKeepsTheLatestFiveAndStartupReclaimsOldPackagesWithoutANewPublish()
    {
        var options = new DbContextOptionsBuilder<DistributishDbContext>()
            .UseSqlite($"Data Source={Path.Combine(root, "distributish.db")}").Options;
        var artifactsPath = Directory.CreateDirectory(Path.Combine(root, "artifacts")).FullName;
        var publishedAt = DateTimeOffset.UtcNow;
        var ids = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).Order().ToArray();
        await using (var db = new DistributishDbContext(options))
        {
            await db.Database.MigrateAsync("20261203065538_AddM3PublicationModel");
            foreach (var appId in new[] { "demo", "other" })
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO Apps (Id, DisplayName, Revision, CreatedAtUtc, UpdatedAtUtc)
                    VALUES ({appId}, {appId}, 1, {publishedAt}, {publishedAt});
                    INSERT INTO Channels (AppId, Id, Revision, CreatedAtUtc)
                    VALUES ({appId}, 'stable', 1, {publishedAt});
                    """);
            }

            for (var index = 0; index < ids.Length; index++)
            {
                // Six M3 releases have identical timestamps. A larger ID in the same channel
                // was published earlier, and another app uses the same channel name.
                var appId = index == 7 ? "other" : "demo";
                var time = index >= 6 ? publishedAt.AddDays(-1) : publishedAt;
                var arch = index is 0 or 6 ? "arm64" : "x64";
                var build = index == 0 ? 120 : index;
                var id = ids[index];
                var artifact = Guid.NewGuid();
                var key = $"{id:N}.bin";
                byte[] bytes = [(byte)index];
                await File.WriteAllBytesAsync(Path.Combine(artifactsPath, key), bytes);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO Releases (Id, AppId, ChannelId, Platform, Architecture, Build, DisplayVersion,
                        ReleaseNotes, Revision, IsDiscarded, CreatedAtUtc, UpdatedAtUtc, PublishedAtUtc, CurrentArtifactId)
                    VALUES ({id}, {appId}, 'stable', 'windows', {arch}, {build}, 'M3', '', 2, 0,
                        {time}, {time}, {time}, {artifact});
                    INSERT INTO Artifacts (Id, ReleaseId, SourceUploadSessionId, StorageKey, FileName, Length,
                        Sha256, IsAvailable, CreatedAtUtc)
                    VALUES ({artifact}, {id}, {id.ToString("N")}, {key}, 'setup.bin', 1, {Digest(bytes)}, 1, {time});
                    """);
            }
            await db.Database.MigrateAsync("20261203072202_AddChannelRetention");
        }

        await using var host = new ManagementHost(root);
        host.SetConfiguration("Distributish:SigningKeyPath", "");
        using var client = Anonymous(host);
        await using var migrated = new DistributishDbContext(options);
        Assert.False(migrated.Database.HasPendingModelChanges());
        Assert.Contains("href=\"/apps/demo\"", await client.GetStringAsync("/"));
        var expected = ids[1..6].Append(ids[7]).ToArray();
        Assert.Equal(expected, await migrated.Releases.Where(release => !release.IsDiscarded)
            .OrderBy(release => release.Id).Select(release => release.Id).ToArrayAsync());
        Assert.Equal(120, await migrated.PublishedInstallerTargets.Where(target => target.Architecture == "arm64")
            .Select(target => target.HighestBuild).SingleAsync());

        var timer = Stopwatch.StartNew();
        while (await migrated.Releases.AnyAsync(release => release.IsDiscarded) && timer.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);
        Assert.Equal(expected.Length, await migrated.Releases.CountAsync());
        Assert.Equal(expected.Length, await migrated.Artifacts.CountAsync());
        Assert.Equal(expected.Select(id => $"{id:N}.bin"), Directory.GetFiles(artifactsPath).Select(Path.GetFileName).Order());
        Assert.Equal("{\"status\":\"no_update\"}", await client.GetStringAsync(Updates + "0"));
        host.SetConfiguration("Distributish:SigningKeyPath", Path.Combine(root, "test-signing.pem"));
        await RunMaintenance(host);
        var found = await client.GetFromJsonAsync<JsonElement>(Updates + "0");
        var manifestUrl = found.GetProperty("manifest_url").GetString()!;
        var signatureUrl = found.GetProperty("signature_url").GetString()!;
        var raw = await client.GetByteArrayAsync(manifestUrl);
        var signature = await client.GetByteArrayAsync(signatureUrl);
        var full = JsonSerializer.Deserialize<JsonElement>(raw).GetProperty("full");
        Assert.Equal(new byte[] { 5 }, await client.GetByteArrayAsync(full.GetProperty("url").GetString()));
        await host.DisposeAsync();
        await using var restart = new ManagementHost(root);
        using var restarted = Anonymous(restart);
        Assert.Equal(raw, await restarted.GetByteArrayAsync(manifestUrl));
        Assert.Equal(signature, await restarted.GetByteArrayAsync(signatureUrl));
    }
}
