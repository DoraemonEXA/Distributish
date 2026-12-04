using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Distributish.Tests;

public sealed partial class BrowserFormsTests
{
    [Theory]
    [InlineData(null, "可以直接登录", "You can sign in without a code")]
    [InlineData("JBSWY3DPEHPK3PXP", "请输入验证码", "Enter your code.")]
    public async Task LanguageFormRemembersChoiceAcrossPagesAndPreservesReturnQuery(
        string? secret, string chinesePrompt, string englishPrompt)
    {
        await using var host = new ManagementHost(root, adminTotpSecret: secret);
        using var browser = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd("fr, zh-SG;q=0.9, en;q=0.7");

        const string login = "/admin/login?returnUrl=%2Fadmin%3Fcreate%3Dtrue";
        var chinese = WebUtility.HtmlDecode(await ReadPage(browser, login));
        Assert.Contains("<html lang=\"zh-CN\"", chinese);
        Assert.Contains(chinesePrompt, chinese);
        Assert.Contains($"name=\"returnUrl\" value=\"{login}\"", chinese);

        using var switchToEnglish = await SetLanguage(browser, chinese, "en", login);
        Assert.Equal(HttpStatusCode.Redirect, switchToEnglish.StatusCode);
        Assert.Equal(login, switchToEnglish.Headers.Location?.OriginalString);
        Assert.Contains(switchToEnglish.Headers.GetValues("Set-Cookie"), value => value.Contains("max-age=", StringComparison.OrdinalIgnoreCase));
        var english = await ReadPage(browser, login);
        Assert.Contains("<html lang=\"en\"", english);
        Assert.Contains(englishPrompt, english);
        Assert.Contains("Open management", await ReadPage(browser, "/"));

        const string unknown = "/no-such-page?sample=1";
        using var missing = await browser.GetAsync(unknown);
        var missingHtml = await missing.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains($"name=\"returnUrl\" value=\"{unknown}\"", missingHtml);
        using var switchBack = await SetLanguage(browser, missingHtml, "zh-CN", unknown);
        Assert.Equal(unknown, switchBack.Headers.Location?.OriginalString);
        using var chineseMissing = await browser.GetAsync(unknown);
        Assert.Equal(HttpStatusCode.NotFound, chineseMissing.StatusCode);
        Assert.Contains("找不到页面", WebUtility.HtmlDecode(await chineseMissing.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task UnsupportedLanguageFallsBackAndSwitchOnlyAcceptsSupportedCulturesAndLocalReturns()
    {
        await using var host = new ManagementHost(root);
        using var browser = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd("fr-FR");
        var html = await ReadPage(browser, "/");
        Assert.Contains("<html lang=\"en\"", html);
        using var withoutToken = await browser.PostAsync("/language", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["culture"] = "zh-CN",
            ["returnUrl"] = "/"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, withoutToken.StatusCode);
        using var unknown = await SetLanguage(browser, html, "fr", "/");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var local = await SetLanguage(browser, html, "zh-CN", "https://example.org/");
        Assert.Equal("/", local.Headers.Location?.OriginalString);
        var home = WebUtility.HtmlDecode(await ReadPage(browser, "/"));
        Assert.Contains("进入管理后台", home);
    }

    private static Task<HttpResponseMessage> SetLanguage(HttpClient browser, string html, string culture, string returnUrl)
    {
        var token = Regex.Match(html, @"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""");
        Assert.True(token.Success);
        return browser.PostAsync("/language", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value),
            ["culture"] = culture,
            ["returnUrl"] = returnUrl
        }));
    }
}
