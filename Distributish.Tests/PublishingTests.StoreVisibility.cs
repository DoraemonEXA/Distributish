using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Distributish.Storage;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [Fact]
    public async Task StoreVisibilityChangesWithoutRepublishingOrInterruptingDistribution()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var visitor = Anonymous(host);
        var app = await Read<AppView>(await ci.PostAsJsonAsync($"{Api}/apps", new { id = "demo", displayName = "Demo" }));
        Assert.False(app.IsPublicInStore);
        byte[] bytes = [10, 20, 30];
        var release = await PublishInstaller(ci, 120, bytes);
        string[] storeUrls = ["/apps/demo", release.ReleaseUrl, "/api/v1/apps/demo/logo"];

        Assert.Contains(release.ReleaseUrl, await ci.GetStringAsync("/admin/apps/demo"));
        foreach (var isPublic in new[] { false, true, false })
        {
            if (isPublic != app.IsPublicInStore)
            {
                app = await Read<AppView>(await ci.PutAsJsonAsync($"{Api}/apps/demo",
                    new UpdateAppRequest(app.DisplayName, app.Revision, isPublic)));
            }
            Assert.Equal(isPublic, app.IsPublicInStore);
            Assert.Equal(isPublic, (await visitor.GetStringAsync("/")).Contains("href=\"/apps/demo\""));
            foreach (var url in storeUrls)
            {
                using var page = await visitor.GetAsync(url);
                Assert.Equal(isPublic ? HttpStatusCode.OK : HttpStatusCode.NotFound, page.StatusCode);
                using var preview = await ci.GetAsync(url);
                Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            }
            var update = await visitor.GetFromJsonAsync<JsonElement>(Updates + "119");
            Assert.Contains(release.Id.ToString(), update.GetProperty("manifest_url").GetString());
            Assert.Equal(bytes, await visitor.GetByteArrayAsync(release.DownloadUrl));
        }
    }
}
