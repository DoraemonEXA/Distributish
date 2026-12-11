using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.Data.Sqlite;

namespace Distributish.Tests;

public sealed partial class UploadTests : IDisposable
{
    private const string Api = "/api/v1/manage";
    private const string CiKey = "disposable-upload-test-key";
    private readonly string root = Directory.CreateTempSubdirectory("distributish-uploads-").FullName;

    [Fact]
    public async Task InterruptedUploadResumesFromCommittedOffsetAndPreservesConcurrentNotes()
    {
        var bytes = "one complete installer"u8.ToArray();
        Guid draftId;
        Session upload;
        await using (var host = new ManagementHost(root, CiKey))
        using (var client = Client(host))
        {
            draftId = (await CreateDraft(client)).Id;
            upload = await Reserve(client, draftId, bytes);
            await InitializeTus(client, draftId, upload, bytes);
            Assert.Equal(HttpStatusCode.NoContent, (await Append(client, upload, 0, bytes[..8])).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await Append(client, upload, 0, bytes[..8])).StatusCode);
            Assert.Equal(8, await Offset(client, upload));

            var draft = await GetDraft(client, draftId);
            using var blocked = await client.PutAsJsonAsync($"{Api}/drafts/{draftId}",
                new UpdateDraftRequest(draft.DisplayVersion, 121, "wrong build", draft.Revision));
            Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
            using var targetChange = await client.PutAsJsonAsync($"{Api}/drafts/{draftId}",
                new UpdateDraftRequest(draft.DisplayVersion, draft.Build, draft.ReleaseNotes, draft.Revision, Platform: "android"));
            Assert.Equal(HttpStatusCode.Conflict, targetChange.StatusCode);
            using var architectureChange = await client.PutAsJsonAsync($"{Api}/drafts/{draftId}",
                new UpdateDraftRequest(draft.DisplayVersion, draft.Build, draft.ReleaseNotes, draft.Revision, Architecture: "arm64"));
            Assert.Equal(HttpStatusCode.Conflict, architectureChange.StatusCode);
            using var edited = await client.PutAsJsonAsync($"{Api}/drafts/{draftId}",
                new UpdateDraftRequest("display changed", 120, "edited during transfer", draft.Revision));
            edited.EnsureSuccessStatusCode();
        }

        await using var restarted = new ManagementHost(root, CiKey);
        using var ci = Client(restarted);
        var recovered = await Reserve(ci, draftId, bytes);
        Assert.Equal(upload.Id, recovered.Id);
        Assert.Equal(8, await Offset(ci, recovered));
        using var last = await Append(ci, recovered, 8, bytes[8..]);
        Assert.Equal(HttpStatusCode.NoContent, last.StatusCode);
        Assert.Equal(bytes.Length.ToString(), last.Headers.GetValues("Upload-Offset").Single());
        await AwaitState(ci, recovered, "ready");
        var updated = await GetDraft(ci, draftId);
        Assert.Equal("edited during transfer", updated.ReleaseNotes);
        Assert.Equal("display changed", updated.DisplayVersion);
        Assert.Equal(120, updated.Build);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(root, "artifacts")));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task PreflightEnforcesFourGiBWithoutAllocatingTheDeclaredFileAndRequiresPublicationPermission()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var client = Client(host);
        var draft = await CreateDraft(client);
        const long max = 4L * 1024 * 1024 * 1024;
        var digest = Digest([]);
        using var changedBuild = await client.PostAsJsonAsync($"{Api}/drafts/{draft.Id}/uploads",
            new { build = 119, fileName = "setup.bin", length = max, sha256 = digest });
        Assert.Equal(HttpStatusCode.Conflict, changedBuild.StatusCode);
        using var changedTarget = await client.PostAsJsonAsync($"{Api}/drafts/{draft.Id}/uploads",
            new CreateUploadRequest("setup.bin", max, digest, Build: draft.Build, Platform: "android", Architecture: "universal"));
        Assert.Equal(HttpStatusCode.Conflict, changedTarget.StatusCode);
        using var tooLarge = await ReserveRaw(client, draft.Id, max + 1, digest);
        Assert.False(tooLarge.IsSuccessStatusCode);
        using var boundary = await ReserveRaw(client, draft.Id, max, digest);
        var session = await ReadSession(boundary);
        using var other = await ReserveRaw(client, draft.Id, max - 1, digest);
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        using var anon = host.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await ReserveRaw(anon, draft.Id, max, digest)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(session.StatusPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Tus(anon, HttpMethod.Head, session.UploadUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Append(anon, session, 0, [1])).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/artifacts/{session.Id}")).StatusCode);
    }

    [Fact]
    public async Task RecoveringALostCreationResponseNeverResetsExistingBytes()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        var draft = await CreateDraft(ci);
        var bytes = "stable resumable resource"u8.ToArray();
        var session = await Reserve(ci, draft.Id, bytes);
        await InitializeTus(ci, draft.Id, session, bytes);
        Assert.Equal(HttpStatusCode.NoContent, (await Append(ci, session, 0, bytes[..6])).StatusCode);

        using var repeated = await ReserveRaw(ci, draft.Id, bytes.Length, Digest(bytes));
        repeated.EnsureSuccessStatusCode();
        var json = await repeated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(session.Id, json.GetProperty("id").GetString());
        Assert.Equal(session.UploadUrl, json.GetProperty("resourceUrl").GetString());
        using var duplicateCreate = await CreateTusResource(ci, draft.Id, session, bytes);
        Assert.Equal(HttpStatusCode.Conflict, duplicateCreate.StatusCode);
        Assert.Equal(6, await Offset(ci, session));
    }

    [Fact]
    public async Task AnAppendExtendsTheDeadlineButOffsetQueriesAndRestartsDoNot()
    {
        var clock = new UploadClock(DateTimeOffset.UtcNow);
        var bytes = "expiry test"u8.ToArray();
        Session session;
        Guid draftId;
        await using (var host = new ManagementHost(root, CiKey, timeProvider: clock))
        using (var ci = Client(host))
        {
            draftId = (await CreateDraft(ci)).Id;
            session = await Reserve(ci, draftId, bytes);
            await InitializeTus(ci, draftId, session, bytes);
            clock.Advance(TimeSpan.FromHours(23));
            Assert.Equal(HttpStatusCode.NoContent, (await Append(ci, session, 0, bytes[..2])).StatusCode);
        }
        await using var restarted = new ManagementHost(root, CiKey, timeProvider: clock);
        using var client = Client(restarted);
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        Assert.Equal(2, await Offset(client, session));
        clock.Advance(TimeSpan.FromSeconds(1));
        using var expired = await Append(client, session, 2, bytes[2..]);
        Assert.False(expired.IsSuccessStatusCode);
        await AwaitState(client, session, "expired");
        var replacement = await Reserve(client, draftId, bytes);
        Assert.NotEqual(session.Id, replacement.Id);
    }

    [Fact]
    public async Task CreatingTheEmptyTusResourceLaterDoesNotExtendTheReservation()
    {
        var clock = new UploadClock(DateTimeOffset.UtcNow.AddHours(-23));
        await using var host = WithoutAutomaticMaintenance(clock);
        using var ci = Client(host);
        var draft = await CreateDraft(ci);
        var bytes = "unwritten package"u8.ToArray();
        var session = await Reserve(ci, draft.Id, bytes);
        clock.Advance(TimeSpan.FromHours(23));
        await InitializeTus(ci, draft.Id, session, bytes);
        Assert.Equal(0, await Offset(ci, session));
        clock.Advance(TimeSpan.FromHours(1));
        await RunMaintenance(host);
        await AwaitState(ci, session, UploadStatuses.Expired);
        Assert.Null((await GetDraft(ci, draft.Id)).ActiveUpload);
    }

    [Fact]
    public async Task NewReservationCanReplaceExpiredSessionWithoutAStatusReadOrSweep()
    {
        var clock = new UploadClock(DateTimeOffset.UtcNow);
        await using var host = WithoutAutomaticMaintenance(clock);
        using var ci = Client(host);
        var draft = await CreateDraft(ci);
        var expired = await Reserve(ci, draft.Id, [1]);
        clock.Advance(TimeSpan.FromHours(24));
        using var lateCreation = await CreateTusResource(ci, draft.Id, expired, [1]);
        Assert.Equal(HttpStatusCode.Conflict, lateCreation.StatusCode);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "uploads"), expired.Id + "*"));
        var next = await Reserve(ci, draft.Id, [2]);
        Assert.NotEqual(expired.Id, next.Id);
        await AwaitState(ci, expired, UploadStatuses.Expired);
        Assert.Equal(next.Id, (await GetDraft(ci, draft.Id)).ActiveUpload!.Id);
    }

    private static HttpClient Client(ManagementHost host)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CiKey);
        return client;
    }

    private static async Task<DraftView> CreateDraft(HttpClient client)
    {
        using var app = await client.PostAsJsonAsync($"{Api}/apps", new CreateAppRequest("demo", "Demo"));
        app.EnsureSuccessStatusCode();
        using var draft = await client.PostAsJsonAsync($"{Api}/drafts",
            new CreateDraftRequest("demo", "stable", "windows", "x64", "1.2", 120));
        draft.EnsureSuccessStatusCode();
        return (await draft.Content.ReadFromJsonAsync<DraftView>())!;
    }

    private static async Task<DraftView> GetDraft(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<DraftView>($"{Api}/drafts/{id}"))!;

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static Task<HttpResponseMessage> ReserveRaw(HttpClient client, Guid draftId, long length, string sha256) =>
        client.PostAsJsonAsync($"{Api}/drafts/{draftId}/uploads", new { build = 120, fileName = "setup.bin", length, sha256 });

    private static async Task<Session> Reserve(HttpClient client, Guid draftId, byte[] bytes)
    {
        using var response = await ReserveRaw(client, draftId, bytes.Length, Digest(bytes));
        return await ReadSession(response);
    }

    private static async Task<Session> ReadSession(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new Session(json.GetProperty("id").GetString()!);
    }

    private static async Task InitializeTus(HttpClient client, Guid draftId, Session session, byte[] bytes)
    {
        using var response = await CreateTusResource(client, draftId, session, bytes);
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        Assert.Equal(new Uri(client.BaseAddress!, session.UploadUrl).AbsolutePath,
            new Uri(client.BaseAddress!, response.Headers.Location!).AbsolutePath);
    }

    private static Task<HttpResponseMessage> CreateTusResource(HttpClient client, Guid draftId, Session session, byte[] bytes)
    {
        static string Field(string key, string value) => $"{key} {Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}";
        var fields = new[] { Field("sessionId", session.Id), Field("releaseId", draftId.ToString()),
            Field("filename", "setup.bin"), Field("sha256", Digest(bytes)) };
        return Tus(client, HttpMethod.Post, $"{Api}/upload-content",
            [("Upload-Length", bytes.Length.ToString(CultureInfo.InvariantCulture)), ("Upload-Metadata", string.Join(',', fields))]);
    }

    private static async Task<long> Offset(HttpClient client, Session session)
    {
        using var response = await Tus(client, HttpMethod.Head, session.UploadUrl);
        response.EnsureSuccessStatusCode();
        return long.Parse(response.Headers.GetValues("Upload-Offset").Single(), CultureInfo.InvariantCulture);
    }

    private static Task<HttpResponseMessage> Append(HttpClient client, Session session, long offset, byte[] bytes) =>
        Tus(client, HttpMethod.Patch, session.UploadUrl, [("Upload-Offset", offset.ToString(CultureInfo.InvariantCulture))], bytes);

    private static async Task<HttpResponseMessage> Tus(HttpClient client, HttpMethod method, string path,
        (string Name, string Value)[]? headers = null, byte[]? bytes = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Tus-Resumable", "1.0.0");
        foreach (var (name, value) in headers ?? [])
            request.Headers.Add(name, value);
        if (bytes is not null)
        {
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
        }
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> AwaitState(HttpClient client, Session session, string state)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        JsonElement result;
        do
        {
            result = await client.GetFromJsonAsync<JsonElement>(session.StatusPath);
            if (result.GetProperty("status").GetString() == state)
                return result;
            await Task.Delay(50);
        }
        while (timer.Elapsed < TimeSpan.FromSeconds(15));
        throw new TimeoutException($"Expected {state} for session {session.Id}. Last status was {result}.");
    }

    private sealed record Session(string Id)
    {
        public string UploadUrl => $"{Api}/upload-content/{Id}";
        public string StatusPath => $"{Api}/uploads/{Id}";
    }

    private sealed class UploadClock(DateTimeOffset start) : TimeProvider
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
