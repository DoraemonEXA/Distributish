using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [Fact]
    public async Task ApplicationDescriptionRendersSafeBasicMarkdownOnStorefrontRoutes()
    {
        const string description = """
            # Overview
            **Private by default** with `local history`.

            - Track prices
            - Read the [project guide](https://example.org/docs)

            如果希望更多功能，推荐使用https://github.com/Ray-lea/Argus。

            1. Keep snake_case_names and *short notes*.
            2. See [manual](https://example.org/wiki/App_(desktop)?a=1&b=2).

            <script>alert('unsafe')</script> [unsafe link](javascript:alert(1))
            """;
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var visitor = Anonymous(host);
        var app = await CreateApp(ci);
        await Read<AppView>(await ci.PutAsJsonAsync($"{Api}/apps/demo",
            new UpdateAppRequest("Demo", app.Revision, Description: description)));
        var draft = await Read<DraftView>(await ci.PostAsJsonAsync($"{Api}/drafts",
            new CreateDraftRequest("demo", "stable", "windows", "x64", "1.2.0", 120,
                ExternalUrl: "https://example.org/download")));
        await Read<PublishedReleaseView>(await PublishRaw(ci, draft.Id, draft.Revision));

        foreach (var path in new[] { "/", "/apps/demo" })
        {
            var encodedHtml = await visitor.GetStringAsync(path);
            Assert.Contains("&lt;script&gt;alert", encodedHtml);
            Assert.Contains("unsafe", encodedHtml);
            Assert.Contains("&lt;/script&gt;", encodedHtml);
            Assert.DoesNotContain("<script>", encodedHtml);
            Assert.DoesNotContain("href=\"javascript:", encodedHtml, StringComparison.OrdinalIgnoreCase);

            var html = WebUtility.HtmlDecode(encodedHtml);
            Assert.Contains("<h3>Overview</h3>", html);
            Assert.Contains("<strong>Private by default</strong>", html);
            Assert.Contains("<code>local history</code>", html);
            Assert.Contains("<ul><li>Track prices</li>", html);
            Assert.Contains("<ol><li>Keep snake_case_names and <em>short notes</em>.</li>", html);
            Assert.Contains("href=\"https://example.org/wiki/App_(desktop)?a=1&amp;b=2\"", encodedHtml);
            Assert.Matches("<a\\b[^>]*href=\\\"https://example\\.org/docs\\\"[^>]*>project guide</a>", html);
            Assert.Matches("如果希望更多功能，推荐使用<a\\b[^>]*href=\\\"https://github\\.com/Ray-lea/Argus\\\"[^>]*>https://github\\.com/Ray-lea/Argus</a>", html);
            Assert.Contains("unsafe link", html);
        }
    }

    [Fact]
    public async Task ExternalBuildIsVisibleOnlyAfterPublicationAndSkippedBySignedUpdates()
    {
        const string url = "https://github.com/example/project/releases/tag/v2?file=x64&lang=en";
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var visitor = Anonymous(host);
        var app = await CreateApp(ci);
        string[] links = ["https://example.org/docs", "https://example.org/support"];
        app = await Read<AppView>(await ci.PutAsJsonAsync($"{Api}/apps/demo",
            new UpdateAppRequest("Example", app.Revision, Description: "Project <details>", ProjectLinks: links)));
        // Older clients can still rename an app and edit a draft without resending the new fields.
        app = await Read<AppView>(await ci.PutAsJsonAsync($"{Api}/apps/demo", new { displayName = "Demo", expectedRevision = app.Revision }));
        Assert.Equal(links, app.ProjectLinks);
        var hosted = await PublishInstaller(ci, 120);
        var draft = await Read<DraftView>(await ci.PostAsJsonAsync($"{Api}/drafts",
            new CreateDraftRequest("demo", "stable", "windows", "x64", "2.0", 121, ExternalUrl: url)));
        var draftPath = $"{Api}/drafts/{draft.Id}";
        draft = await Read<DraftView>(await ci.PutAsJsonAsync(draftPath,
            new UpdateDraftRequest("2.0", 121, "Notes", draft.Revision)));
        Assert.Equal(url, draft.ExternalUrl);
        Assert.DoesNotContain("github.com", await visitor.GetStringAsync("/apps/demo"));
        using var invalid = await ci.PutAsJsonAsync(draftPath, new UpdateDraftRequest("2.0", 121, "", draft.Revision, "/relative"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var release = await Read<PublishedReleaseView>(await PublishRaw(ci, draft.Id, draft.Revision));
        Assert.Null(release.Artifact);
        Assert.Equal(url, release.DownloadUrl);
        Assert.Equal(release, await Read<PublishedReleaseView>(await PublishRaw(ci, draft.Id, 0)));
        foreach (var path in new[] { "/", "/apps/demo", release.ReleaseUrl })
            Assert.Contains($"href=\"{WebUtility.HtmlEncode(url)}\"", await visitor.GetStringAsync(path));
        var detail = await visitor.GetStringAsync("/apps/demo");
        Assert.Contains("Project &lt;details&gt;", detail);
        Assert.All(links, link => Assert.Contains($"href=\"{link}\"", detail));
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync("/api/v1/apps/demo/logo")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/api/v1/releases/{release.Id}/manifest.json")).StatusCode);
        Assert.Contains(hosted.Id.ToString(), await visitor.GetStringAsync(Updates + "119"));
        Assert.Equal("no_update", (await visitor.GetFromJsonAsync<JsonElement>(Updates + "120")).GetProperty("status").GetString());
        using var scope = host.Services.CreateScope();
        var releases = scope.ServiceProvider.GetRequiredService<ReleaseManagementService>();
        var review = await releases.ReviewDeletionAsync("demo", release.Id);
        await releases.DeleteReleaseAsync("demo", release.Id, review.Fingerprint(), "121");
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(release.ReleaseUrl)).StatusCode);
        Assert.DoesNotContain("github.com", await visitor.GetStringAsync("/apps/demo"));
    }

    [Fact]
    public async Task ProjectAndDownloadLinksCanBeValidatedAndClearedBeforePublication()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        var app = await Read<AppView>(await ci.PostAsJsonAsync($"{Api}/apps",
            new CreateAppRequest("demo", "Demo", true, "Description", ["https://example.org"])));
        foreach (var update in new[]
        {
            new UpdateAppRequest("Demo", app.Revision, ProjectLinks: ["javascript:alert(1)"]),
            new UpdateAppRequest("Demo", app.Revision, ProjectLinks: Enumerable.Repeat("https://example.org", 6).ToArray()),
            new UpdateAppRequest("Demo", app.Revision, Description: new string('a', 2001))
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await ci.PutAsJsonAsync($"{Api}/apps/demo", update)).StatusCode);
        app = await Read<AppView>(await ci.PutAsJsonAsync($"{Api}/apps/demo",
            new UpdateAppRequest("Demo", app.Revision, Description: "", ProjectLinks: [])));
        Assert.Null(app.Description);
        Assert.Empty(app.ProjectLinks);
        var draft = await CreateDraft(ci, 120);
        var path = $"{Api}/drafts/{draft.Id}";
        var updateDraft = new UpdateDraftRequest("2.0", 120, "", draft.Revision, "https://example.org/file");
        draft = await Read<DraftView>(await ci.PutAsJsonAsync(path, updateDraft));
        draft = await Read<DraftView>(await ci.PutAsJsonAsync(path, updateDraft with { ExternalUrl = "", ExpectedRevision = draft.Revision }));
        Assert.Null(draft.ExternalUrl);
        Assert.Equal(HttpStatusCode.Conflict, (await PublishRaw(ci, draft.Id, draft.Revision)).StatusCode);
        await Read<DraftView>(await ci.PutAsJsonAsync(path, updateDraft with { ExpectedRevision = draft.Revision }));
        var file = await UploadReady(ci, draft.Id, [12, 34]);
        var release = await Read<PublishedReleaseView>(await PublishRaw(ci, draft.Id, (await GetDraft(ci, draft.Id)).Revision));
        Assert.Equal(file, release.Artifact);
        Assert.Equal(updateDraft.ExternalUrl, release.ExternalUrl);
        var html = await ci.GetStringAsync(release.ReleaseUrl);
        Assert.Contains(release.DownloadUrl!, html);
        Assert.Contains(release.ExternalUrl!, html);
        Assert.Contains(file.Sha256, await ci.GetStringAsync($"/api/v1/releases/{release.Id}/manifest.json"));
    }

    [Fact]
    public async Task BrandingIsAtomicBoundedAndPersistsAcrossRestart()
    {
        var title = new string('A', SiteBranding.MaxTitleLength);
        var png = LogoTests.CreatePng(256, 256, 4096);
        await using (var host = new ManagementHost(root, CiKey))
        {
            using var firstVisit = Anonymous(host);
            Assert.Contains("<link rel=\"icon\" href=\"/favicon.ico\"", await firstVisit.GetStringAsync("/"));
            var icon = await firstVisit.GetByteArrayAsync("/favicon.ico");
            Assert.True(icon.AsSpan().StartsWith(new byte[] { 0, 0, 1, 0 }));
            using var admin = Anonymous(host);
            await SignInForStorage(admin);
            var token = await FormToken(admin, "/admin");
            async Task<string?> Save(string value, long revision, byte[]? image = null)
            {
                using var body = new MultipartFormDataContent
                {
                    { new StringContent(token), "__RequestVerificationToken" },
                    { new StringContent(value), "title" },
                    { new StringContent(revision.ToString()), "revision" }
                };
                if (image != null) body.Add(new ByteArrayContent(image), "logo", "logo.png");
                using var response = await admin.PostAsync("/admin/branding", body);
                return response.Headers.Location?.OriginalString;
            }
            Assert.Contains("=title", await Save(title + "x", 1));
            Assert.Contains("=too-large", await Save(title, 1, new byte[LogoService.MaxLogoBytes + 1]));
            Assert.Contains("=invalid-png", await Save(title, 1, [1, 2, 3]));
            Assert.Contains("=saved", await Save(title, 1, png));
            Assert.Contains("=dimensions", await Save(title, 2, LogoTests.CreatePng(257, 1, 4096)));
            Assert.Contains("=dimensions", await Save(title, 2, LogoTests.CreatePng(1, 257, 4096)));
            var errorPage = WebUtility.HtmlDecode(await admin.GetStringAsync("/admin?brandingResult=dimensions"));
            Assert.Contains("256 × 256 pixels", errorPage);
            Assert.Contains("between 1 and 256 pixels", errorPage);
            Assert.Contains("=changed", await Save("Stale", 1));
        }
        await using var restarted = new ManagementHost(root, CiKey);
        using var visitor = Anonymous(restarted);
        Assert.Equal(png, await visitor.GetByteArrayAsync("/api/v1/site/logo"));
        var html = WebUtility.HtmlDecode(await visitor.GetStringAsync("/"));
        Assert.Contains($"Application store · {title}</title>", html);
        Assert.Contains("<link rel=\"icon\" type=\"image/png\" href=\"/api/v1/site/logo?v=2\"", html);
        Assert.DoesNotContain("href=\"/favicon.ico\"", html);
        Assert.DoesNotContain("site-branding", html);
    }
}
