using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Distributish.Tests;

public sealed partial class BrowserFormsTests
{
    [Theory]
    [InlineData("en", "Resource version is required.")]
    [InlineData("zh-CN", "请填写资源版本。")]
    public async Task MissingResourceVersionKeepsTheResourceFormAndItsRuntime(string language, string message)
    {
        await using var host = new ManagementHost(root, CiKey);
        using var browser = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CiKey);
        browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        using var app = await browser.PostAsJsonAsync("/api/v1/manage/apps", new CreateAppRequest("demo", "Demo"));
        app.EnsureSuccessStatusCode();

        const string path = "/admin/apps/demo?resource=true";
        var form = await ReadPage(browser, path);
        using var result = await PostForm(browser, path, form, "create-draft", new()
        {
            ["NewDraft.Runtime"] = "game-runtime"
        });
        var html = WebUtility.HtmlDecode(await result.Content.ReadAsStringAsync());
        Assert.Contains(message, html);
        Assert.Contains("game-runtime", InputFor(html, "NewDraft.Runtime"));
        Assert.DoesNotContain("NewDraft.DisplayVersion", html);
    }

    [Fact]
    public async Task ChineseBrowserValidationDoesNotChangeEnglishApiErrors()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var browser = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CiKey);
        browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN");

        var createHtml = await ReadPage(browser, "/admin?create=true");
        using var browserResult = await PostForm(browser, "/admin?create=true", createHtml, "create-app", new()
        {
            ["NewApp.Id"] = "bad/id",
            ["NewApp.DisplayName"] = "Demo",
            ["NewApp.IsPublicInStore"] = "false"
        });
        Assert.Equal(HttpStatusCode.OK, browserResult.StatusCode);
        var browserHtml = WebUtility.HtmlDecode(await browserResult.Content.ReadAsStringAsync());
        Assert.Contains("应用 ID 必须由 1 至 64 个小写字母、数字或连字符组成", browserHtml);

        using var apiResult = await browser.PostAsJsonAsync(
            "/api/v1/manage/apps",
            new CreateAppRequest("bad/id", "Demo"));
        Assert.Equal(HttpStatusCode.BadRequest, apiResult.StatusCode);
        using var problem = JsonDocument.Parse(await apiResult.Content.ReadAsStreamAsync());
        Assert.Equal(
            "App ID must be 1-64 lowercase letters, numbers, or hyphens and cannot start or end with a hyphen.",
            problem.RootElement.GetProperty("detail").GetString());
    }
}
