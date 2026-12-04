using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;
using Distributish.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [Fact]
    public async Task OnlyAdministratorCookiesCanChangeStorageAndInvalidSettingsLeaveDiskActive()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var admin = Anonymous(host);
        using var ci = Client(host);
        foreach (var client in new[] { admin, ci })
        {
            using var denied = await client.PostAsync("/admin/storage",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["action"] = "local" }));
            Assert.Equal("/admin/login", denied.Headers.Location?.AbsolutePath);
        }
        Assert.DoesNotContain("release-storage-title", await ci.GetStringAsync("/admin"));
        await SignInForStorage(admin);
        using var missingToken = await admin.PostAsync("/admin/storage",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["action"] = "local" }));
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
        foreach (var provider in new[] { "railway", "r2", "custom" })
        {
            var html = await admin.GetStringAsync("/admin?storageProvider=" + provider);
            Assert.Contains("release-storage-title", html);
            Assert.Contains("type=\"password\"", html);
            if (provider == "railway") Assert.Contains("https://t3.storageapi.dev", html);
            if (provider == "r2") Assert.Contains("Account ID or S3 endpoint", html);
        }
        var location = await PostStorage(admin, new() { ["action"] = "create", ["provider"] = "custom" });
        Assert.Contains("storageResult=fields", location);
        var factory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        Assert.Empty(await db.StorageDestinations.ToListAsync());
    }

    // Set the documented test variables to run this contract against an emulator or a disposable private bucket.
    [BucketFact]
    public async Task S3PackagesSurviveSwitchesRetriesAndRestartAndRetireWithTheirRelease()
    {
        var credentials = BucketForm();
        var data = RandomNumberGenerator.GetBytes(16 * 1024 * 1024 + 117);
        Guid draftId;
        string download;
        string patchDownload;
        Guid resourceId;
        await using (var host = new ManagementHost(root, CiKey))
        {
            using var admin = Anonymous(host);
            using var ci = Client(host);
            await SignInForStorage(admin);
            await CreateApp(ci);
            var local = await PublishInstaller(ci, 119);
            Assert.Contains("storageResult=saved", await PostStorage(admin, credentials));
            var localRelease = await Publish(ci, local.Id, 0);
            Assert.Equal(new byte[] { 119 }, await admin.GetByteArrayAsync(localRelease.DownloadUrl));
            var draft = await CreateDraft(ci, 120);
            draftId = draft.Id;
            using var reserved = await ReserveRaw(ci, draft.Id, draft.Build, "setup.bin", data);
            reserved.EnsureSuccessStatusCode();
            Assert.Contains("storageResult=saved", await PostStorage(admin, new() { ["action"] = "local" }));

            var factory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            var original = await db.StorageDestinations.AsNoTracking().SingleAsync();
            Assert.False(original.Active);
            Assert.DoesNotContain(credentials["secretKey"], original.ProtectedCredentials);
            Assert.DoesNotContain(credentials["secretKey"], await admin.GetStringAsync("/admin"));

            // Fail the SQLite attachment after the multipart object is durable. Restart with the same
            // database and staged content to test recovery of that exact object.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fail_bucket_attach BEFORE INSERT ON Artifacts WHEN NEW.DestinationId IS NOT NULL
                BEGIN SELECT RAISE(ABORT, 'interrupted attachment'); END;
                """);
            var session = await Read<UploadReservation>(reserved);
            var key = $"{Guid.NewGuid():N}.bin";
            await db.UploadSessions.Where(u => u.Id == session.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.FinalStorageKey, key));
            using var s3 = new AmazonS3Client(credentials["accessKey"], credentials["secretKey"], new AmazonS3Config
            {
                ServiceURL = original.Endpoint, AuthenticationRegion = original.Region, ForcePathStyle = original.PathStyle
            });
            var objectKey = $"distributish/{original.Id:N}/{key}";
            var interrupted = await s3.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
                { BucketName = original.Bucket, Key = objectKey });
            var unrelated = await s3.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
                { BucketName = original.Bucket, Key = objectKey + ".other" });
            try
            {
                static string Field(string k, string v) => k + " " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(v));
                var metadata = string.Join(",", Field("sessionId", session.Id), Field("releaseId", draft.Id.ToString()),
                    Field("filename", "setup.bin"), Field("sha256", Digest(data)));
                using var created = await Tus(ci, HttpMethod.Post, session.UploadUrl,
                    [("Upload-Length", data.Length.ToString()), ("Upload-Metadata", metadata)]);
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                using var patched = await Tus(ci, HttpMethod.Patch, session.ResourceUrl, [("Upload-Offset", "0")], data);
                Assert.Equal(HttpStatusCode.NoContent, patched.StatusCode);
                await RunMaintenance(host);
                Assert.Equal("waitingRetry", (await db.UploadSessions.AsNoTracking().SingleAsync(u => u.ReleaseId == draftId)).Status);
                var pending = await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
                    { BucketName = original.Bucket, Prefix = objectKey });
                Assert.DoesNotContain(pending.MultipartUploads ?? [], p => p.UploadId == interrupted.UploadId);
                Assert.Contains(pending.MultipartUploads ?? [], p => p.UploadId == unrelated.UploadId);
            }
            finally
            {
                await s3.AbortMultipartUploadAsync(original.Bucket, objectKey + ".other", unrelated.UploadId);
            }
        }
        await using (var host = new ManagementHost(root, CiKey))
        {
            using var admin = Anonymous(host);
            using var ci = Client(host);
            await SignInForStorage(admin);
            var factory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_bucket_attach");
            await RunMaintenance(host);
            var draft = await GetDraft(ci, draftId);
            var artifact = Assert.Single(await db.Artifacts.Where(a => a.ReleaseId == draftId).ToListAsync());
            Assert.NotNull(artifact.DestinationId);
            Assert.False(File.Exists(Path.Combine(root, "artifacts", artifact.StorageKey)));
            download = $"/api/v1/artifacts/{artifact.Id}/download";
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(download)).StatusCode);
            await Publish(ci, draft.Id, draft.Revision);

            var id = artifact.DestinationId.Value.ToString();
            var rotation = new Dictionary<string, string>(credentials) { ["id"] = id, ["action"] = "rotate" };
            Assert.Contains("storageResult=saved", await PostStorage(admin, rotation));
            Assert.False(await db.StorageDestinations.AnyAsync(d => d.Active));
            Assert.Contains("storageResult=saved", await PostStorage(admin, new() { ["action"] = "activate", ["id"] = id }));
            var resource = await NewResource(ci, 36);
            resourceId = resource.Id;
            await UploadReady(ci, resource.Id, [1, 2, 3]);
            var patch = await UploadReady(ci, resource.Id, [4, 5, 6], new(35, Digest([35]), "vcdiff"));
            patchDownload = $"/api/v1/artifacts/{patch.Id}/download";
            await Publish(ci, resourceId, (await SelectInstallers(ci, resourceId, draftId)).Revision);
            Assert.Contains("storageResult=saved", await PostStorage(admin, new() { ["action"] = "local" }));
        }
        await using (var host = new ManagementHost(root, CiKey))
        {
            using var client = Anonymous(host);
            var manifest = await client.GetStringAsync($"/api/v1/releases/{resourceId}/manifest.json");
            Assert.Contains(patchDownload, manifest);
            Assert.Equal(64, (await client.GetByteArrayAsync($"/api/v1/releases/{resourceId}/manifest.sig")).Length);
            Assert.Equal(new byte[] { 4, 5, 6 }, await client.GetByteArrayAsync(patchDownload));
            using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, download));
            Assert.Equal(data.LongLength, head.Content.Headers.ContentLength);
            Assert.Equal($"\"{Digest(data)}\"", head.Headers.ETag!.Tag, ignoreCase: true);
            using var partial = await Range(client, download, data.Length - 120, null, head.Headers.ETag);
            Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
            Assert.Equal(data[^120..], await partial.Content.ReadAsByteArrayAsync());
            using var invalid = await Range(client, download, data.Length, null);
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, invalid.StatusCode);
            using var full = await Range(client, download, 1, 2, new EntityTagHeaderValue("\"other\""));
            Assert.Equal(HttpStatusCode.OK, full.StatusCode);
            Assert.Equal(data, await full.Content.ReadAsByteArrayAsync());

            using var scope = host.Services.CreateScope();
            var releases = scope.ServiceProvider.GetRequiredService<ReleaseManagementService>();
            foreach (var (id, version) in new[] { (resourceId, "36"), (draftId, "120") })
            {
                var review = await releases.ReviewDeletionAsync("demo", id);
                await releases.DeleteReleaseAsync("demo", id, review.Fingerprint(), version);
            }
            await RunMaintenance(host);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(download)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(patchDownload)).StatusCode);
            var factory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            Assert.False(await db.Artifacts.AnyAsync(a => a.DestinationId != null));
        }
    }

    private static Dictionary<string, string> BucketForm()
    {
        static string Setting(string name, string? fallback = null) =>
            Environment.GetEnvironmentVariable("DISTRIBUTISH_TEST_S3_" + name) ?? fallback
                ?? throw new InvalidOperationException("Missing test bucket setting " + name);
        var provider = Setting("PROVIDER", "custom");
        return new()
        {
            ["action"] = "create", ["provider"] = provider, ["endpoint"] = Setting("ENDPOINT"),
            ["bucket"] = Setting("BUCKET"), ["region"] = Setting("REGION", "auto"),
            ["style"] = Setting("STYLE", provider == "railway" ? "virtual" : "path"),
            ["accessKey"] = Setting("ACCESS_KEY"), ["secretKey"] = Setting("SECRET_KEY")
        };
    }

    private static async Task SignInForStorage(HttpClient browser)
    {
        var token = await FormToken(browser, "/admin/login");
        using var response = await browser.PostAsync("/admin/session",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
        Assert.Equal("/admin", response.Headers.Location?.OriginalString);
    }

    private static async Task<string> PostStorage(HttpClient browser, Dictionary<string, string> fields)
    {
        var data = new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = await FormToken(browser, "/admin") };
        using var response = await browser.PostAsync("/admin/storage", new FormUrlEncodedContent(data));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString;
    }

    private static async Task<string> FormToken(HttpClient browser, string path)
    {
        var html = await browser.GetStringAsync(path);
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success);
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private sealed class BucketFactAttribute : FactAttribute
    {
        public BucketFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISTRIBUTISH_TEST_S3_ENDPOINT")))
                Skip = "Set DISTRIBUTISH_TEST_S3_ENDPOINT to run against a test bucket.";
        }
    }
}
