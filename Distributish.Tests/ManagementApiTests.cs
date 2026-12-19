using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.Data.Sqlite;

namespace Distributish.Tests;

public sealed partial class ManagementApiTests : IDisposable
{
    private const string Api = "/api/v1/manage";
    private readonly string root = Directory.CreateTempSubdirectory("distributish-tests-").FullName;
    private readonly string ciKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task AppsChannelsAndLogosPersistAcrossRestarts()
    {
        byte[] fallback;
        byte[] custom = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "demo-logo.png"));
        Guid releaseId;
        using (var host = new ManagementHost(root, ciKey))
        using (var client = CreateCiClient(host))
        {
            var app = await CreateApp(client);
            Assert.Equal(["stable"], app.Channels);
            fallback = await client.GetByteArrayAsync(app.LogoUrl);
            app = await Read<AppView>(await client.PutAsJsonAsync($"{Api}/apps/demo",
                new UpdateAppRequest("Demo Studio", app.Revision)));
            Assert.Equal(fallback, await client.GetByteArrayAsync(app.LogoUrl));

            app = await Read<AppView>(await client.PostAsJsonAsync($"{Api}/apps/demo/channels", new CreateChannelRequest("beta")));
            Assert.Equal(["beta", "stable"], app.Channels);
            var windows = await CreateDraft(client, Draft());
            var linux = await CreateDraft(client, Draft() with { ChannelId = "beta", Platform = "linux", Architecture = "arm64" });
            Assert.NotEqual(windows.Id, linux.Id);
            releaseId = windows.Id;
        }
        using (var host = new ManagementHost(root, ciKey))
        using (var client = CreateCiClient(host))
        {
            var app = await client.GetFromJsonAsync<AppView>($"{Api}/apps/demo");
            Assert.Equal("Demo Studio", app!.DisplayName);
            Assert.Equal(fallback, await client.GetByteArrayAsync(app.LogoUrl));
            var draft = await client.GetFromJsonAsync<DraftView>($"{Api}/drafts/{releaseId}");
            const string notes = "First line\nFixed <Enter> on login";
            var updated = await Read<DraftView>(await client.PutAsJsonAsync($"{Api}/drafts/{releaseId}",
                new UpdateDraftRequest("v1.2", 121, notes, draft!.Revision)));
            Assert.Equal(notes, updated.ReleaseNotes);
            var drafts = await client.GetFromJsonAsync<DraftView[]>($"{Api}/apps/demo/drafts");
            Assert.Equal("", Assert.Single(drafts!, item => item.Id != releaseId).ReleaseNotes);
            app = await Read<AppView>(await UploadLogo(client, app, custom));
            Assert.Equal(HttpStatusCode.BadRequest, (await UploadLogo(client, app, [1, 2, 3])).StatusCode);
            Assert.Equal(custom, await client.GetByteArrayAsync(app.LogoUrl));
        }
        using (var host = new ManagementHost(root, ciKey))
        using (var client = CreateCiClient(host))
        {
            Assert.Equal(custom, await client.GetByteArrayAsync($"{Api}/apps/demo/logo"));
            var draft = await client.GetFromJsonAsync<DraftView>($"{Api}/drafts/{releaseId}");
            Assert.Equal(121, draft!.Build);
            Assert.Equal("First line\nFixed <Enter> on login", draft.ReleaseNotes);
        }
    }

    [Fact]
    public async Task ConcurrentCreationConflictsIdentifyOriginalAndStaleWritesPreserveEdits()
    {
        using var host = new ManagementHost(root, ciKey);
        using var client = CreateCiClient(host);
        await CreateApp(client);
        var request = Draft();
        var responses = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => client.PostAsJsonAsync($"{Api}/drafts", request)));
        var created = await Read<DraftView>(Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created));
        foreach (var response in responses.Where(r => r.StatusCode != HttpStatusCode.Created))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(created.Id, problem.GetProperty("existingReleaseId").GetGuid());
        }
        var route = $"{Api}/drafts/{created.Id}";
        var nextBuild = await CreateDraft(client, request with { Build = 121 });
        var arm = await CreateDraft(client, request with { Architecture = "arm64" });
        var edit = new UpdateDraftRequest("1.2.1", 122, "CI saved this", created.Revision);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(route, edit with { Build = 121 })).StatusCode);
        Assert.Equal(121, (await client.GetFromJsonAsync<DraftView>($"{Api}/drafts/{nextBuild.Id}"))!.Build);
        var updated = await Read<DraftView>(await client.PutAsJsonAsync(route, edit));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(route, edit with { ReleaseNotes = "Old form" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"{route}?expectedRevision={created.Revision}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{Api}/drafts", request with { Build = 122 })).StatusCode);
        Assert.Equal(edit.ReleaseNotes, (await client.GetFromJsonAsync<DraftView>(route))!.ReleaseNotes);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{route}?expectedRevision={updated.Revision}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(route)).StatusCode);
        var visible = await client.GetFromJsonAsync<DraftView[]>($"{Api}/apps/demo/drafts");
        Assert.DoesNotContain(visible!, item => item.Id == created.Id);
        Assert.Contains(visible!, item => item.Id == arm.Id);
        Assert.NotEqual(created.Id, (await CreateDraft(client, request with { Build = 122 })).Id);
    }

    [Fact]
    public async Task ManagementRoutesValidateInputsAndDescribeAuthentication()
    {
        using var host = new ManagementHost(root, ciKey);
        using var client = CreateCiClient(host);
        await CreateApp(client);
        var draft = await CreateDraft(client, Draft());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{Api}/drafts",
            new { appId = "demo", channelId = "stable", platform = "windows", architecture = "x64", displayVersion = "v1" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{Api}/drafts", Draft() with { Platform = "bad/target" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"{Api}/drafts/{draft.Id}",
            new { displayVersion = "v2", build = 130, releaseNotes = "", expectedRevision = draft.Revision, platform = "bad/target" })).StatusCode);
        var moved = await Read<DraftView>(await client.PutAsJsonAsync($"{Api}/drafts/{draft.Id}",
            new { displayVersion = "v2", build = 130, releaseNotes = "", expectedRevision = draft.Revision, platform = " LINUX " }));
        Assert.Equal(("linux", draft.Architecture), (moved.Platform, moved.Architecture));
        var spec = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        Assert.StartsWith("3.1", spec.GetProperty("openapi").GetString());
        Assert.True(spec.GetProperty("paths").TryGetProperty($"{Api}/drafts/{{id}}", out _));
        var paths = spec.GetProperty("paths");
        var parameters = paths.GetProperty($"{Api}/apps/{{id}}/channels/{{channel}}/parameters");
        Assert.True(parameters.TryGetProperty("get", out _));
        Assert.True(parameters.GetProperty("put").GetProperty("responses").TryGetProperty("409", out _));
        var schemas = spec.GetProperty("components").GetProperty("schemas");
        foreach (var name in new[] { "ChannelParametersView", "UpdateChannelParametersRequest", "UpdateReply" })
        {
            var fields = schemas.GetProperty(name).GetProperty("properties").GetProperty("parameters");
            Assert.Equal("object", fields.GetProperty("type").GetString());
            var presets = fields.GetProperty("properties");
            Assert.Equal(2, presets.EnumerateObject().Count());
            Assert.Equal("int64", presets.GetProperty("min_app_build").GetProperty("format").GetString());
            Assert.Equal("int64", presets.GetProperty("min_resource_version").GetProperty("format").GetString());
        }
        Assert.True(paths.GetProperty($"{Api}/drafts/{{id}}/inspect-artifact").TryGetProperty("post", out _));
        Assert.True(paths.GetProperty($"{Api}/upload-content").TryGetProperty("post", out _));
        var resource = paths.GetProperty($"{Api}/upload-content/{{sessionId}}");
        Assert.True(resource.TryGetProperty("head", out _));
        Assert.True(resource.GetProperty("patch").GetProperty("responses").TryGetProperty("409", out _));
        var schemes = spec.GetProperty("components").GetProperty("securitySchemes");
        Assert.Equal("bearer", schemes.GetProperty("CiBearer").GetProperty("scheme").GetString());
        Assert.Equal("cookie", schemes.GetProperty("AdminCookie").GetProperty("in").GetString());
        Assert.Equal(2, spec.GetProperty("security").GetArrayLength());
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{Api}/apps/demo/logo")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/apps/demo/logo")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/releases/{draft.Id}")).StatusCode);
    }

    [Fact]
    public void InvalidDataDirectoryStopsStartupAndIdentifiesThePath()
    {
        var file = Path.Combine(root, "ordinary-file");
        File.WriteAllText(file, "This is a file.");
        using var host = new ManagementHost(file);
        var failure = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains(file, failure.ToString());
    }

    private HttpClient CreateCiClient(ManagementHost host)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ciKey);
        return client;
    }

    private static async Task<AppView> CreateApp(HttpClient client) =>
        await Read<AppView>(await client.PostAsJsonAsync($"{Api}/apps", new CreateAppRequest("demo", "Demo")));

    private static CreateDraftRequest Draft() => new("demo", "stable", "windows", "x64", "1.2.0", 120);

    private static async Task<DraftView> CreateDraft(HttpClient client, CreateDraftRequest request) =>
        await Read<DraftView>(await client.PostAsJsonAsync($"{Api}/drafts", request));

    private static async Task<HttpResponseMessage> UploadLogo(HttpClient client, AppView app, byte[] bytes)
    {
        using var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return await client.PutAsync($"{app.LogoUrl}?expectedRevision={app.Revision}", file);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}
