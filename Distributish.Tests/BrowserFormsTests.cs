using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Distributish.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace Distributish.Tests;

public sealed partial class BrowserFormsTests : IDisposable
{
    private const string CiKey = "browser-form-test-ci-key";
    private readonly string root = Directory.CreateTempSubdirectory("distributish-browser-forms-").FullName;

    [Fact]
    public async Task RenderedFormsCreateEditAndDiscardDraftWithoutLosingConcurrencyState()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var browser = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CiKey);

        var createAppHtml = await ReadPage(browser, "/admin?create=true");
        Assert.Contains("NewApp.Id", createAppHtml);
        Assert.Contains("NewApp.DisplayName", createAppHtml);
        var visibility = InputFor(createAppHtml, "NewApp.IsPublicInStore");
        Assert.Contains("value=\"false\"", visibility);
        Assert.Contains("checked", visibility);
        Assert.Contains("required", visibility);
        var fields = new Dictionary<string, string>
        {
            ["NewApp.Id"] = "demo",
            ["NewApp.DisplayName"] = "Demo Studio"
        };
        using var missingChoice = await PostForm(browser, "/admin?create=true", createAppHtml, "create-app", fields);
        Assert.Contains("Choose a storefront visibility.", await missingChoice.Content.ReadAsStringAsync());
        fields["NewApp.IsPublicInStore"] = "true";
        var createApp = await PostForm(browser, "/admin?create=true", createAppHtml, "create-app", fields);
        Assert.Equal(HttpStatusCode.Redirect, createApp.StatusCode);
        Assert.Equal("/admin/apps/demo", createApp.Headers.Location?.AbsolutePath);
        Assert.True((await browser.GetFromJsonAsync<AppView>("/api/v1/manage/apps/demo"))!.IsPublicInStore);

        var createDraftHtml = await ReadPage(browser, "/admin/apps/demo?create=true");
        Assert.Contains("NewDraft.Build", createDraftHtml);
        var createDraft = await PostForm(browser, "/admin/apps/demo?create=true", createDraftHtml, "create-draft", new()
        {
            ["NewDraft.ChannelId"] = "stable",
            ["NewDraft.Platform"] = "windows",
            ["NewDraft.Architecture"] = "x64",
            ["NewDraft.DisplayVersion"] = "1.2.0",
            ["NewDraft.Build"] = "120",
            ["NewDraft.ReleaseNotes"] = "Initial notes"
        });
        Assert.Equal(HttpStatusCode.Redirect, createDraft.StatusCode);
        var draftPath = Assert.IsType<Uri>(createDraft.Headers.Location).AbsolutePath;
        Assert.Matches("^/admin/drafts/[0-9a-f-]+$", draftPath);
        var draftId = Guid.Parse(draftPath[(draftPath.LastIndexOf('/') + 1)..]);

        var editHtml = await ReadPage(browser, draftPath);
        Assert.Contains(@"value=""windows""", InputFor(editHtml, "Edit.Platform"));
        Assert.Contains(@"value=""x64""", InputFor(editHtml, "Edit.Architecture"));
        Assert.Matches(@"<a\b[^>]*href=""/admin/apps/demo""[^>]*>Demo Studio</a>", editHtml);
        Assert.Contains(@"value=""1""", InputFor(editHtml, "Edit.ExpectedRevision"));
        Assert.Matches(@"<details\b(?![^>]*\bopen\b)[^>]*>", editHtml);
        Assert.Contains("Review and confirm", editHtml);
        Assert.Contains(@"value=""1""", InputFor(editHtml, "Discard.ExpectedRevision"));
        Assert.DoesNotContain(@"type=""number""", InputFor(editHtml, "Edit.ExpectedRevision"));

        var missingRevision = await PostForm(browser, draftPath, editHtml, "edit-draft", new()
        {
            ["Edit.DisplayVersion"] = "should-not-save",
            ["Edit.Build"] = "999",
            ["Edit.ReleaseNotes"] = "Missing revision"
        });
        var missingRevisionHtml = await missingRevision.Content.ReadAsStringAsync();
        Assert.Contains("This draft changed while you were editing.", missingRevisionHtml);
        var unchanged = await browser.GetFromJsonAsync<DraftView>($"/api/v1/manage/drafts/{draftId}");
        Assert.Equal("Initial notes", unchanged!.ReleaseNotes);
        Assert.Equal(1, unchanged.Revision);

        using (var ciUpdate = await browser.PutAsJsonAsync(
            $"/api/v1/manage/drafts/{draftId}",
            new UpdateDraftRequest("1.2.1", 121, "CI saved this", 1)))
        {
            Assert.Equal(HttpStatusCode.OK, ciUpdate.StatusCode);
        }

        var stale = await PostForm(browser, draftPath, editHtml, "edit-draft", new()
        {
            ["Edit.DisplayVersion"] = "1.2.0-local",
            ["Edit.Build"] = "122",
            ["Edit.Platform"] = "android",
            ["Edit.Architecture"] = "universal",
            ["Edit.ReleaseNotes"] = "Browser text",
            ["Edit.ExpectedRevision"] = "1"
        });
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        var staleHtml = await stale.Content.ReadAsStringAsync();
        Assert.Contains("This draft changed while you were editing.", staleHtml);
        Assert.Contains("CI saved this", staleHtml);
        Assert.Contains("Browser text", staleHtml);
        Assert.Contains(@"value=""android""", InputFor(staleHtml, "Edit.Platform"));
        Assert.Contains(@"value=""universal""", InputFor(staleHtml, "Edit.Architecture"));
        Assert.Contains(@"value=""2""", InputFor(staleHtml, "Edit.ExpectedRevision"));

        var resubmit = await PostForm(browser, draftPath, staleHtml, "edit-draft", new()
        {
            ["Edit.DisplayVersion"] = "1.2.0-local",
            ["Edit.Build"] = "122",
            ["Edit.Platform"] = "android",
            ["Edit.Architecture"] = "universal",
            ["Edit.ReleaseNotes"] = "Browser text",
            ["Edit.ExpectedRevision"] = "2"
        });
        Assert.Equal(HttpStatusCode.OK, resubmit.StatusCode);
        var savedHtml = await resubmit.Content.ReadAsStringAsync();
        Assert.DoesNotContain("This draft changed while you were editing.", savedHtml);
        Assert.Contains(@"value=""3""", InputFor(savedHtml, "Discard.ExpectedRevision"));
        Assert.Contains("android / universal", savedHtml);

        var otherDraft = await browser.PostAsJsonAsync(
            "/api/v1/manage/drafts",
            new CreateDraftRequest("demo", "stable", "windows", "x64", "1.2.2", 124));
        Assert.Equal(HttpStatusCode.Created, otherDraft.StatusCode);
        var sameBuildCollision = await PostForm(browser, draftPath, savedHtml, "edit-draft", new()
        {
            ["Edit.DisplayVersion"] = "1.2.0-local",
            ["Edit.Build"] = "124",
            ["Edit.Platform"] = "windows",
            ["Edit.Architecture"] = "x64",
            ["Edit.ReleaseNotes"] = "Browser text",
            ["Edit.ExpectedRevision"] = "3"
        });
        var collisionHtml = await sameBuildCollision.Content.ReadAsStringAsync();
        Assert.Contains("Another active package draft already uses this target and build.", collisionHtml);
        Assert.DoesNotContain("This draft changed while you were editing.", collisionHtml);

        var discard = await PostForm(browser, draftPath, collisionHtml, "discard-draft", new()
        {
            ["Discard.ExpectedRevision"] = "3"
        });
        Assert.Equal(HttpStatusCode.Redirect, discard.StatusCode);
        Assert.Equal("/admin/apps/demo", discard.Headers.Location?.AbsolutePath);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(draftPath)).StatusCode);
    }

    private static async Task<string> ReadPage(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static Task<HttpResponseMessage> PostForm(
        HttpClient client,
        string path,
        string html,
        string handler,
        Dictionary<string, string> fields)
    {
        var token = Regex.Match(
            html,
            @"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""");
        Assert.True(token.Success, "The rendered form did not contain an antiforgery token.");
        fields["_handler"] = handler;
        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value);
        return client.PostAsync(path, new FormUrlEncodedContent(fields));
    }

    private static string InputFor(string html, string name)
    {
        var match = Regex.Match(
            html,
            $@"<input(?=[^>]*name=""{Regex.Escape(name)}"")[^>]*>");
        Assert.True(match.Success, $"No input named '{name}' was rendered.");
        return match.Value;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

}
