using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace Distributish.Tests;

public sealed class SiteSettingsTests : IDisposable
{
    private const string CiKey = "settings-test-ci-key";
    private const string TotpSecret = "JBSWY3DPEHPK3PXP";
    private readonly string root = Directory.CreateTempSubdirectory("distributish-settings-").FullName;

    [Fact]
    public async Task AdminPageShowsEffectivePathsWithoutExposingSecrets()
    {
        await using var host = new ManagementHost(root, CiKey, TotpSecret);
        using var browser = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CiKey);

        using var response = await browser.GetAsync("/admin");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Website settings", html);
        Assert.Contains(WebUtility.HtmlEncode(root), html);
        Assert.Contains(WebUtility.HtmlEncode(Path.Combine(root, "distributish.db")), html);
        Assert.Contains("/api/v1/manage", html);
        Assert.DoesNotContain(CiKey, html);
        Assert.DoesNotContain(TotpSecret, html);

        using var anonymous = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        await AssertSettingsHiddenAsync(anonymous, "/");
        await AssertSettingsHiddenAsync(anonymous, "/admin/login");
        await AssertSettingsHiddenAsync(anonymous, "/admin");

        using var directComponent = await anonymous.GetAsync("/admin/site-settings");
        Assert.Equal(HttpStatusCode.NotFound, directComponent.StatusCode);
        AssertSettingsHidden(await directComponent.Content.ReadAsStringAsync());
    }

    private async Task AssertSettingsHiddenAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        AssertSettingsHidden(await response.Content.ReadAsStringAsync());
    }

    private void AssertSettingsHidden(string html)
    {
        Assert.DoesNotContain("Website settings", html);
        Assert.DoesNotContain("Data protection keys", html);
        Assert.DoesNotContain("/api/v1/manage", html);
        Assert.DoesNotContain(WebUtility.HtmlEncode(root), html);
        Assert.DoesNotContain(CiKey, html);
        Assert.DoesNotContain(TotpSecret, html);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
