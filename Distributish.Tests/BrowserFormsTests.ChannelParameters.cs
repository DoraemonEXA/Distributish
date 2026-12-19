using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Distributish.Storage;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Distributish.Tests;

public sealed partial class BrowserFormsTests
{
    [Fact]
    public async Task ChannelParameterFormPreservesTypesRejectsDuplicatesAndHandlesConflicts()
    {
        await using var host = new ManagementHost(root, CiKey);
        using var browser = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CiKey);
        using (var created = await browser.PostAsJsonAsync("/api/v1/manage/apps", new CreateAppRequest("demo", "Demo")))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        const string appPath = "/admin/apps/demo";
        const string formPath = "/admin/apps/demo/channels/stable/parameters";
        const string apiPath = "/api/v1/manage/apps/demo/channels/stable/parameters";
        var appHtml = await ReadPage(browser, appPath);
        Assert.Contains($"href=\"{formPath}\"", appHtml);
        Assert.Contains("stable", appHtml);
        Assert.Contains("Edit parameters", appHtml);

        var initialHtml = await ReadPage(browser, formPath);
        Assert.Contains("Clients decide whether to require an update", initialHtml);
        Assert.Contains("Publicly readable, so do not store secrets.", initialHtml);
        Assert.Contains("data-add-parameter", initialHtml);
        Assert.Contains(ChannelParameters.MinAppBuild, initialHtml);
        Assert.Contains(ChannelParameters.MinResourceVersion, initialHtml);
        Assert.Contains("value=\"1\"", InputFor(initialHtml, "Parameters.ExpectedRevision"));

        var fields = PresetFields(expectedRevision: 1);
        fields["Parameters.Rows[0].Value"] = "0";
        AddCustom(fields, 2, "message", "string", "first line\nsecond line");
        AddCustom(fields, 3, "enabled", "boolean", "false");
        AddCustom(fields, 4, "limit", "integer", long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddCustom(fields, 5, "empty", "string", "");
        using var savedResponse = await PostForm(browser, formPath, initialHtml, "channel-parameters", fields);
        Assert.Equal(HttpStatusCode.OK, savedResponse.StatusCode);
        var savedHtml = await savedResponse.Content.ReadAsStringAsync();
        Assert.Contains("Channel parameters saved.", savedHtml);
        Assert.Contains("first line\nsecond line", WebUtility.HtmlDecode(savedHtml));

        var saved = await browser.GetFromJsonAsync<ChannelParametersView>(apiPath);
        Assert.Equal(2, saved!.Revision);
        Assert.Equal(0, saved.Parameters.GetProperty(ChannelParameters.MinAppBuild).GetInt64());
        Assert.False(saved.Parameters.TryGetProperty(ChannelParameters.MinResourceVersion, out _));
        Assert.Equal("first line\nsecond line", saved.Parameters.GetProperty("message").GetString());
        Assert.False(saved.Parameters.GetProperty("enabled").GetBoolean());
        Assert.Equal(long.MaxValue, saved.Parameters.GetProperty("limit").GetInt64());
        Assert.Equal("", saved.Parameters.GetProperty("empty").GetString());

        var duplicateFields = PresetFields(expectedRevision: 2);
        AddCustom(duplicateFields, 2, "same", "string", "one");
        AddCustom(duplicateFields, 3, "same", "integer", "2");
        using var duplicateResponse = await PostForm(browser, formPath, savedHtml, "channel-parameters", duplicateFields);
        Assert.Equal(HttpStatusCode.OK, duplicateResponse.StatusCode);
        var duplicateHtml = await duplicateResponse.Content.ReadAsStringAsync();
        Assert.Contains("Parameter 'same' occurs more than once.", WebUtility.HtmlDecode(duplicateHtml));
        Assert.Equal(2, (await browser.GetFromJsonAsync<ChannelParametersView>(apiPath))!.Revision);

        var incompleteFields = new Dictionary<string, string> { ["Parameters.ExpectedRevision"] = "2" };
        using var incompleteResponse = await PostForm(browser, formPath, duplicateHtml, "channel-parameters", incompleteFields);
        Assert.Equal(HttpStatusCode.OK, incompleteResponse.StatusCode);
        Assert.Contains("The submitted parameter form was incomplete.", await incompleteResponse.Content.ReadAsStringAsync());
        Assert.Equal(2, (await browser.GetFromJsonAsync<ChannelParametersView>(apiPath))!.Revision);

        var current = await browser.PutAsJsonAsync(apiPath, new UpdateChannelParametersRequest(2,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["server"] = "current" })));
        current.EnsureSuccessStatusCode();
        var conflictFields = PresetFields(expectedRevision: 2);
        AddCustom(conflictFields, 2, "browser", "string", "preserved");
        using var conflictResponse = await PostForm(browser, formPath, savedHtml, "channel-parameters", conflictFields);
        Assert.Equal(HttpStatusCode.OK, conflictResponse.StatusCode);
        var conflictHtml = await conflictResponse.Content.ReadAsStringAsync();
        Assert.Contains("These channel parameters changed while you were editing.", conflictHtml);
        Assert.Contains("Currently saved channel parameters", conflictHtml);
        Assert.Contains("server", conflictHtml);
        Assert.Contains("current", conflictHtml);
        Assert.Contains("browser", conflictHtml);
        Assert.Contains("preserved", conflictHtml);
        Assert.Contains("value=\"3\"", InputFor(conflictHtml, "Parameters.ExpectedRevision"));

        var retryFields = PresetFields(expectedRevision: 3);
        AddCustom(retryFields, 2, "browser", "string", "preserved");
        using var retryResponse = await PostForm(browser, formPath, conflictHtml, "channel-parameters", retryFields);
        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);
        var final = await browser.GetFromJsonAsync<ChannelParametersView>(apiPath);
        Assert.Equal(4, final!.Revision);
        Assert.Equal("preserved", final.Parameters.GetProperty("browser").GetString());
    }

    private static Dictionary<string, string> PresetFields(long expectedRevision)
    {
        var fields = new Dictionary<string, string>
        {
            ["Parameters.ExpectedRevision"] = expectedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var presets = new[]
        {
            (ChannelParameters.MinAppBuild, "integer"),
            (ChannelParameters.MinResourceVersion, "integer")
        };
        for (var index = 0; index < presets.Length; index++)
        {
            fields[$"Parameters.Rows[{index}].Key"] = presets[index].Item1;
            fields[$"Parameters.Rows[{index}].Type"] = presets[index].Item2;
        }
        return fields;
    }

    private static void AddCustom(Dictionary<string, string> fields, int index, string key, string type, string value)
    {
        fields[$"Parameters.Rows[{index}].Key"] = key;
        fields[$"Parameters.Rows[{index}].Type"] = type;
        fields[$"Parameters.Rows[{index}].Value"] = value;
    }
}
