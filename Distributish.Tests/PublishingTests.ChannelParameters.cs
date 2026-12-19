using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Distributish.Storage;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [Fact]
    public async Task ParametersFollowThePublishedChannelWithoutChangingSelectionOrSignedFiles()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var ci = Client(host);
        using var visitor = Anonymous(host);
        await CreateApp(ci);
        await Read<AppView>(await ci.PostAsJsonAsync($"{Api}/apps/demo/channels", new CreateChannelRequest("beta")));

        async Task Save(string channel, long expectedRevision, object parameters) =>
            await Read<ChannelParametersView>(await ci.PutAsJsonAsync($"{Api}/apps/demo/channels/{channel}/parameters",
                new { expectedRevision, parameters }));

        var settings = new
        {
            min_app_build = 999, min_resource_version = 35, message = "Save first"
        };
        await Save("stable", 1, settings);
        await Save("beta", 1, new { min_app_build = 200 });
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(Updates + "119")).StatusCode);

        var stable = await PublishInstaller(ci, 120);
        var resource = await NewResource(ci, 36);
        await UploadReady(ci, resource.Id, [36]);
        await Publish(ci, resource.Id, (await SelectInstallers(ci, resource.Id, stable.Id)).Revision);
        var snapshots = new Dictionary<string, byte[]>();
        foreach (var (path, expected) in new (string, Guid?)[]
        {
            (Updates + "119&runtime_version=R", stable.Id),
            (Updates + "120&runtime_version=R&resource_version=35", resource.Id),
            (Updates + "120", null),
            (Updates.Replace("x64", "x86") + "120", null),
            (Updates.Replace("windows", "linux") + "120", null)
        })
        {
            using var response = await visitor.GetAsync(path);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var found = await Read<JsonElement>(response);
            Assert.Equal(expected.HasValue ? "update" : "no_update", found.GetProperty("status").GetString());
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(settings), found.GetProperty("parameters")));
            if (expected is null) continue;
            foreach (var field in new[] { "manifest_url", "signature_url" })
            {
                var url = found.GetProperty(field).GetString()!;
                Assert.Contains(expected.Value.ToString(), url);
                snapshots.Add(url, await visitor.GetByteArrayAsync(url));
            }
        }

        var betaUpdates = Updates.Replace("stable", "beta") + "200";
        var beta = await CreateDraft(ci, 200, channel: "beta");
        Assert.Equal("""{"status":"no_update"}""", await visitor.GetStringAsync(betaUpdates));
        await UploadReady(ci, beta.Id, [200]);
        await Publish(ci, beta.Id, (await GetDraft(ci, beta.Id)).Revision);
        var betaReply = await visitor.GetFromJsonAsync<JsonElement>(betaUpdates);
        Assert.Equal(200, betaReply.GetProperty("parameters").GetProperty("min_app_build").GetInt64());

        await Save("stable", 2, new { min_app_build = 119 });
        var changed = await visitor.GetFromJsonAsync<JsonElement>(Updates + "119");
        Assert.Equal(119, changed.GetProperty("parameters").GetProperty("min_app_build").GetInt64());
        Assert.False(changed.GetProperty("parameters").TryGetProperty("min_resource_version", out _));
        Assert.Contains(stable.Id.ToString(), changed.GetProperty("manifest_url").GetString());
        foreach (var (url, bytes) in snapshots)
            Assert.Equal(bytes, await visitor.GetByteArrayAsync(url));

        await Save("stable", 3, new { });
        Assert.Equal("""{"status":"no_update"}""", await visitor.GetStringAsync(Updates + "120"));
        Assert.False((await visitor.GetFromJsonAsync<JsonElement>(Updates + "119")).TryGetProperty("parameters", out _));
    }
}
