using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Distributish.Storage;

namespace Distributish.Tests;

public sealed partial class ManagementApiTests
{
    private const string ParametersUrl = $"{Api}/apps/demo/channels/stable/parameters";

    [Fact]
    public async Task ParametersPersistPerChannelAndUseOptimisticRevision()
    {
        using (var host = new ManagementHost(root, ciKey))
        using (var client = CreateCiClient(host))
        {
            await CreateApp(client);
            var initial = await client.GetFromJsonAsync<ChannelParametersView>(ParametersUrl);
            Assert.Equal(1, initial!.Revision);
            Assert.Empty(initial.Parameters.EnumerateObject());

            var request = new
            {
                expectedRevision = initial.Revision,
                parameters = new { show_update_banner = false, min_app_build = 0, notice = "测试", number = long.MaxValue }
            };
            var saved = await Read<ChannelParametersView>(await client.PutAsJsonAsync(ParametersUrl, request));
            Assert.Equal(2, saved.Revision);
            using var stale = await client.PutAsJsonAsync(ParametersUrl, new { expectedRevision = 1, parameters = new { } });
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(2, (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("currentRevision").GetInt64());

            await Read<AppView>(await client.PostAsJsonAsync($"{Api}/apps/demo/channels", new CreateChannelRequest("beta")));
            await Read<AppView>(await client.PostAsJsonAsync($"{Api}/apps", new CreateAppRequest("other", "Other")));
            foreach (var url in new[] { ParametersUrl.Replace("stable", "beta"), ParametersUrl.Replace("demo", "other") })
            {
                var other = await client.GetFromJsonAsync<ChannelParametersView>(url);
                Assert.Equal(1, other!.Revision);
                Assert.Empty(other.Parameters.EnumerateObject());
            }
        }

        using var restart = new ManagementHost(root, ciKey);
        using var ci = CreateCiClient(restart);
        var stable = await ci.GetFromJsonAsync<ChannelParametersView>(ParametersUrl);
        Assert.Equal(2, stable!.Revision);
        Assert.False(stable.Parameters.GetProperty("show_update_banner").GetBoolean());
        Assert.Equal(0, stable.Parameters.GetProperty("min_app_build").GetInt64());
        Assert.Equal(long.MaxValue, stable.Parameters.GetProperty("number").GetInt64());
        Assert.Equal("测试", stable.Parameters.GetProperty("notice").GetString());

        var cleared = await Read<ChannelParametersView>(await ci.PutAsJsonAsync(ParametersUrl,
            new { expectedRevision = stable.Revision, parameters = new { } }));
        Assert.Equal(3, cleared.Revision);
        Assert.Empty(cleared.Parameters.EnumerateObject());
    }

    [Fact]
    public async Task ParametersValidateNamesTypesDuplicatesAndSize()
    {
        using var host = new ManagementHost(root, ciKey);
        using var client = CreateCiClient(host);
        await CreateApp(client);
        foreach (var invalid in new[]
        {
            "[]", "null", """{"min_app_build":"120"}""", """{"min_resource_version":true}""",
            """{"min_app_build":1.5}""", """{"min_resource_version":9223372036854775808}""",
            """{"custom":null}""", """{"custom":{}}""", """{"custom":[]}""", """{" ":true}""",
            """{"duplicate":true,"duplicate":false}"""
        })
        {
            using var content = new StringContent($$"""{"expectedRevision":1,"parameters":{{invalid}}}""",
                Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync(ParametersUrl, content)).StatusCode);
        }

        var message = new string('x', ChannelParameters.MaxBytes - """{"message":""}""".Length);
        using var oversized = await client.PutAsJsonAsync(ParametersUrl,
            new { expectedRevision = 1, parameters = new { message = message + "x" } });
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
        await Read<ChannelParametersView>(await client.PutAsJsonAsync(ParametersUrl,
            new { expectedRevision = 1, parameters = new { message } }));

        var valid = await Read<ChannelParametersView>(await client.PutAsJsonAsync(ParametersUrl,
            new { expectedRevision = 2, parameters = JsonElement.Parse("""{"Flag":true,"flag":false,"negative":-1}""") }));
        Assert.True(valid.Parameters.GetProperty("Flag").GetBoolean());
        Assert.False(valid.Parameters.GetProperty("flag").GetBoolean());
        Assert.Equal(-1, valid.Parameters.GetProperty("negative").GetInt64());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(ParametersUrl.Replace("stable", "missing"))).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ParametersUrl)).StatusCode);
    }
}
