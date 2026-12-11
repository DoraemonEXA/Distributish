using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [BucketFact]
    public async Task DirectApkInspectionUsesTheSealedObjectAndKeepsItInTheBucket()
    {
        var bytes = InstallerFixtures.Apk(130, "1.3.0");
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var admin = Anonymous(host);
        using var bucket = new HttpClient();
        await SignInForStorage(admin);
        await CreateApp(ci);
        Assert.Contains("storageResult=saved", await PostStorage(admin, BucketForm()));
        var draft = await CreateDraft(ci, 120);
        var request = new CreateUploadRequest("game.apk", bytes.Length, Digest(bytes), Build: 120, PreferDirect: true);
        var session = await ReserveDirect(ci, draft.Id, request);
        await SendPart(ci, bucket, session, bytes, 0, bytes.Length);
        var step = await Next(ci, session);
        if (!step.GetProperty("done").GetBoolean())
        {
            var stored = await bucket.GetByteArrayAsync(step.GetProperty("verifyUrl").GetString());
            using var verified = await ci.PostAsJsonAsync(session + "/verify", new { sha256 = Digest(stored) });
            verified.EnsureSuccessStatusCode();
        }
        await RunMaintenance(host);
        var ready = await GetDraft(ci, draft.Id);
        Assert.Equal(("android", "universal", 130L, "1.3.0"),
            (ready.Platform, ready.Architecture, ready.Build, ready.DisplayVersion));
        Assert.Equal("apk", ready.CurrentArtifact?.Inspection?.Format);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "artifacts"), "*", SearchOption.AllDirectories));
    }

    [BucketFact]
    public async Task DirectTransfersResumeAfterRestartAndPreserveVerifiedPublishedBytes()
    {
        var bytes = RandomNumberGenerator.GetBytes(64 * 1024 * 1024);
        const int partSize = 16 * 1024 * 1024;
        var request = new CreateUploadRequest("résumé.zip", bytes.Length, Digest(bytes), Build: 120, PreferDirect: true);
        Guid draftId;
        string session;
        using var bucket = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        await using (var host = new ManagementHost(root, CiKey))
        {
            using var ci = Client(host);
            using var admin = Anonymous(host);
            await SignInForStorage(admin);
            await CreateApp(ci);
            Assert.Contains("storageResult=saved", await PostStorage(admin, BucketForm()));
            var draft = await CreateDraft(ci, 120);
            draftId = draft.Id;
            session = await ReserveDirect(ci, draftId, request);
            for (var n = 0; n < 2; n++)
                await SendPart(ci, bucket, session, bytes, n * partSize, partSize);
        }
        await using var restarted = new ManagementHost(root, CiKey);
        using var publisher = Client(restarted);
        using var anonymous = Anonymous(restarted);
        Assert.Equal(session, await ReserveDirect(publisher, draftId, request));
        for (var n = 2; n < 4; n++)
            await SendPart(publisher, bucket, session, bytes, n * partSize, partSize);
        var sealedStep = await Next(publisher, session);
        if (!sealedStep.GetProperty("done").GetBoolean())
        {
            // Losing the completion response must return the same sealed bytes.
            sealedStep = await Next(publisher, session);
            using var stream = await bucket.GetStreamAsync(sealedStep.GetProperty("verifyUrl").GetString());
            var sha = Convert.ToHexString(await SHA256.HashDataAsync(stream));
            Assert.Equal(request.Sha256, sha, ignoreCase: true);
            using var verified = await publisher.PostAsJsonAsync(session + "/verify", new { sha256 = sha });
            verified.EnsureSuccessStatusCode();
        }
        await RunMaintenance(restarted);
        var ready = await GetDraft(publisher, draftId);
        var original = Assert.IsType<ArtifactView>(ready.CurrentArtifact);
        Assert.Equal(request.Sha256, original.Sha256, ignoreCase: true);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "uploads"), "*", SearchOption.AllDirectories));
        var href = $"/api/v1/artifacts/{original.Id}/download";
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(href + "?direct=1")).StatusCode);

        var wrong = await ReserveDirect(publisher, draftId, request with { Length = 1, Sha256 = Digest([9]) });
        await SendPart(publisher, bucket, wrong, [7], 0, 1);
        using var finish = await publisher.PostAsync(wrong + "/next", null);
        if (finish.IsSuccessStatusCode)
        {
            var confirm = await Read<JsonElement>(finish);
            var saved = await bucket.GetByteArrayAsync(confirm.GetProperty("verifyUrl").GetString());
            Assert.Equal(HttpStatusCode.Conflict, (await publisher.PostAsJsonAsync(wrong + "/verify",
                new { sha256 = Digest(saved) })).StatusCode);
        }
        else Assert.Equal(HttpStatusCode.Conflict, finish.StatusCode);
        ready = await GetDraft(publisher, draftId);
        Assert.Equal(original, ready.CurrentArtifact);
        Assert.Equal("failed", ready.LastUpload?.Status);

        await Publish(publisher, draftId, ready.Revision);
        using var issued = await anonymous.GetAsync(href + "?direct=1");
        Assert.Equal(HttpStatusCode.TemporaryRedirect, issued.StatusCode);
        Assert.True(issued.Headers.CacheControl?.NoStore);
        var location = issued.Headers.Location!;
        var signature = System.Web.HttpUtility.ParseQueryString(location.Query);
        Assert.InRange(int.Parse(signature["X-Amz-Expires"]!), 299, 300);
        using var ranged = new HttpRequestMessage(HttpMethod.Get, location);
        ranged.Headers.Range = new RangeHeaderValue(bytes.Length - 256, null);
        using var tail = await bucket.SendAsync(ranged);
        Assert.Equal(HttpStatusCode.PartialContent, tail.StatusCode);
        Assert.Equal(bytes[^256..], await tail.Content.ReadAsByteArrayAsync());
        using var directHead = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Head, href + "?direct=1"));
        Assert.Equal(HttpStatusCode.TemporaryRedirect, directHead.StatusCode);
        using var bucketHead = await bucket.SendAsync(new HttpRequestMessage(HttpMethod.Head, directHead.Headers.Location));
        Assert.Equal(bytes.LongLength, bucketHead.Content.Headers.ContentLength);
        using var legacy = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Head, href));
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Equal(bytes.LongLength, legacy.Content.Headers.ContentLength);

        using var scope = restarted.Services.CreateScope();
        var releases = scope.ServiceProvider.GetRequiredService<ReleaseManagementService>();
        var review = await releases.ReviewDeletionAsync("demo", draftId);
        await releases.DeleteReleaseAsync("demo", draftId, review.Fingerprint(), "120");
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(href + "?direct=1")).StatusCode);
        await RunMaintenance(restarted);
    }

    [BucketFact]
    public async Task CancelledAndExpiredDirectSessionsCannotFinishOrRetainParts()
    {
        var clock = new PublishingClock(DateTimeOffset.UtcNow);
        await using var host = new ManagementHost(root, CiKey, timeProvider: clock);
        using var ci = Client(host);
        using var admin = Anonymous(host);
        using var bucket = new HttpClient();
        await SignInForStorage(admin);
        await CreateApp(ci);
        Assert.Contains("storageResult=saved", await PostStorage(admin, BucketForm()));
        var draft = await CreateDraft(ci, 120);
        var request = new CreateUploadRequest("empty.bin", 0, Digest([]), Build: 120, PreferDirect: true);
        foreach (var cancel in new[] { true, false })
        {
            var path = await ReserveDirect(ci, draft.Id, request);
            var statusUrl = path[..^"/multipart".Length];
            // Small files (including empty ones) also create multipart handles that must be aborted.
            await SendPart(ci, bucket, path, [], 0, 0);
            if (cancel)
                (await ci.DeleteAsync(statusUrl)).EnsureSuccessStatusCode();
            else
                clock.Advance(TimeSpan.FromHours(25));
            await RunMaintenance(host);
            var status = await ci.GetFromJsonAsync<UploadStatus>(statusUrl);
            Assert.Equal(cancel ? "cancelled" : "expired", status!.Status);
            Assert.Equal(HttpStatusCode.Conflict, (await ci.PostAsync(path + "/next", null)).StatusCode);
            Assert.Null((await GetDraft(ci, draft.Id)).CurrentArtifact);
        }
    }

    private static async Task<string> ReserveDirect(HttpClient ci, Guid draftId, CreateUploadRequest request)
    {
        using var response = await ci.PostAsJsonAsync($"{Api}/drafts/{draftId}/uploads", request);
        var result = await Read<JsonElement>(response);
        Assert.True(result.GetProperty("direct").GetBoolean());
        return $"{Api}/uploads/{result.GetProperty("id").GetString()}/multipart";
    }

    private static async Task<JsonElement> Next(HttpClient ci, string path)
    {
        using var response = await ci.PostAsync(path + "/next", null);
        return await Read<JsonElement>(response);
    }

    private static async Task SendPart(HttpClient ci, HttpClient bucket, string session, byte[] bytes, int offset, int length)
    {
        var step = await Next(ci, session);
        Assert.Equal(offset, step.GetProperty("offset").GetInt32());
        Assert.Equal(length, step.GetProperty("length").GetInt32());
        var signed = new Uri(step.GetProperty("putUrl").GetString()!);
        var headers = System.Web.HttpUtility.ParseQueryString(signed.Query)["X-Amz-SignedHeaders"]!;
        if (length > 0) Assert.Contains("content-length", headers.Split(';'));
        using var content = new ByteArrayContent(bytes, offset, length);
        using var sent = await bucket.PutAsync(step.GetProperty("putUrl").GetString(), content);
        sent.EnsureSuccessStatusCode();
    }
}
