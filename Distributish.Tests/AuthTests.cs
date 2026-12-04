using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Distributish.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Distributish.Tests;

public sealed partial class AuthTests
{
    private const string TotpSecret = "JBSWY3DPEHPK3PXP";
    private const string CiKey = "test-ci-key-with-enough-entropy";

    [Fact]
    public async Task DevelopmentSignInWithoutASecretRequiresAntiforgeryAndIssuesARevocableSession()
    {
        using var dataRoot = new TestDataRoot();
        await using var host = new ManagementHost(dataRoot.Path);
        using var client = CreateClient(host);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/manage/apps")).StatusCode);

        var html = await client.GetStringAsync("/admin/login");
        Assert.DoesNotContain("name=\"code\"", html);
        var fields = new Dictionary<string, string> { ["returnUrl"] = "/admin?create=true" };
        var missingToken = await client.PostAsync("/admin/session", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);

        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(AntiforgeryTokenRegex().Match(html).Groups[1].Value);
        var login = await client.PostAsync("/admin/session", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/admin?create=true", login.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin")).StatusCode);

        host.SetConfiguration("Distributish:AdminTotpSecret", TotpSecret);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/admin")).StatusCode);
        host.SetConfiguration("Distributish:AdminTotpSecret", null);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/admin")).StatusCode);
    }

    [Theory]
    [InlineData("Production", "")]
    [InlineData("Staging", "")]
    [InlineData("Development", TotpSecret)]
    [InlineData("Development", "invalid-key!")]
    public async Task SignInWithoutCodeIsRejectedWhenOtpIsRequired(string environment, string secret)
    {
        using var dataRoot = new TestDataRoot();
        await using var factory = new ManagementHost(dataRoot.Path, adminTotpSecret: secret);
        await using var host = factory.WithWebHostBuilder(builder => builder.UseEnvironment(environment));
        using var client = CreateClient(host);
        var html = await client.GetStringAsync("/admin/login");
        Assert.Contains("name=\"code\"", html);
        var token = WebUtility.HtmlDecode(AntiforgeryTokenRegex().Match(html).Groups[1].Value);
        var login = await PostLoginAsync(client, token, "");
        Assert.Equal("/admin/login?error=invalid", login.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/admin")).StatusCode);
    }

    [Fact]
    public async Task ManagementApiRequiresAValidCredential()
    {
        using var dataRoot = new TestDataRoot();
        await using var host = new ManagementHost(dataRoot.Path, CiKey, TotpSecret);
        using var client = CreateClient(host);

        var anonymous = await client.GetAsync("/api/v1/manage/apps");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-key");
        var wrongKey = await client.GetAsync("/api/v1/manage/apps");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongKey.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CiKey);
        var validKey = await client.GetAsync("/api/v1/manage/apps");
        Assert.Equal(HttpStatusCode.OK, validKey.StatusCode);

        var created = await client.PostAsJsonAsync(
            "/api/v1/manage/apps",
            new { id = "demo", displayName = "Demo Studio" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    [Fact]
    public async Task LoginRequiresAntiforgeryAndConsumesTheTotpCodeOnce()
    {
        using var dataRoot = new TestDataRoot();
        await using var host = new ManagementHost(dataRoot.Path, CiKey, TotpSecret);

        using var missingTokenClient = CreateClient(host);
        var missingToken = await missingTokenClient.PostAsync(
            "/admin/session",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = "000000" }));
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);

        var code = GenerateTotpCode(TotpSecret, DateTimeOffset.UtcNow);
        using var firstClient = CreateClient(host);
        var firstToken = await GetAntiforgeryTokenAsync(firstClient);
        var success = await PostLoginAsync(firstClient, firstToken, code);
        Assert.Equal(HttpStatusCode.Redirect, success.StatusCode);
        Assert.Equal("/admin", success.Headers.Location?.OriginalString);

        using var secondClient = CreateClient(host);
        var secondToken = await GetAntiforgeryTokenAsync(secondClient);
        var replay = await PostLoginAsync(secondClient, secondToken, code);
        Assert.Equal(HttpStatusCode.Redirect, replay.StatusCode);
        Assert.Equal("/admin/login?error=invalid", replay.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task CookieWritesRequireAntiforgeryWhileBearerWritesDoNot()
    {
        using var dataRoot = new TestDataRoot();
        await using var host = new ManagementHost(dataRoot.Path, CiKey, TotpSecret);
        using var client = CreateClient(host);
        var loginToken = await GetAntiforgeryTokenAsync(client, "/admin/login");
        var code = GenerateTotpCode(TotpSecret, DateTimeOffset.UtcNow);
        var login = await PostLoginAsync(client, loginToken, code);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        var missingToken = await client.PostAsJsonAsync(
            "/api/v1/manage/apps",
            new { id = "cookie-without-token", displayName = "Rejected" });
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);

        var antiforgeryToken = await GetAntiforgeryTokenAsync(client, "/admin");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/manage/apps")
        {
            Content = JsonContent.Create(new { id = "cookie-with-token", displayName = "Accepted" })
        };
        request.Headers.Add("RequestVerificationToken", antiforgeryToken);
        var accepted = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
    }

    [Fact]
    public async Task TotpAndCiCredentialsRotateIndependently()
    {
        const string replacementTotpSecret = "KRSXG5DSNFXGOIDB";
        const string replacementCiKey = "replacement-ci-key-with-enough-entropy";
        using var dataRoot = new TestDataRoot();
        await using var host = new ManagementHost(dataRoot.Path, CiKey, TotpSecret);
        using var adminClient = CreateClient(host);
        using var ciClient = CreateClient(host);
        ciClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CiKey);

        var loginToken = await GetAntiforgeryTokenAsync(adminClient);
        var login = await PostLoginAsync(
            adminClient,
            loginToken,
            GenerateTotpCode(TotpSecret, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ciClient.GetAsync("/api/v1/manage/apps")).StatusCode);

        host.SetConfiguration("Distributish:AdminTotpSecret", replacementTotpSecret);
        Assert.Equal(HttpStatusCode.Redirect, (await adminClient.GetAsync("/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ciClient.GetAsync("/api/v1/manage/apps")).StatusCode);

        using var replacementAdminClient = CreateClient(host);
        var replacementToken = await GetAntiforgeryTokenAsync(replacementAdminClient);
        var replacementLogin = await PostLoginAsync(
            replacementAdminClient,
            replacementToken,
            GenerateTotpCode(replacementTotpSecret, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.Redirect, replacementLogin.StatusCode);

        host.SetConfiguration("Distributish:CiKey", replacementCiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ciClient.GetAsync("/api/v1/manage/apps")).StatusCode);
        ciClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", replacementCiKey);
        Assert.Equal(HttpStatusCode.OK, (await ciClient.GetAsync("/api/v1/manage/apps")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await replacementAdminClient.GetAsync("/admin")).StatusCode);

        host.SetConfiguration("Distributish:CiKey", null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ciClient.GetAsync("/api/v1/manage/apps")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await replacementAdminClient.GetAsync("/admin")).StatusCode);

        host.SetConfiguration("Distributish:AdminTotpSecret", null);
        Assert.Equal(HttpStatusCode.Redirect, (await replacementAdminClient.GetAsync("/admin")).StatusCode);

        host.SetConfiguration("Distributish:AdminTotpSecret", replacementTotpSecret);
        Assert.Equal(HttpStatusCode.Redirect, (await replacementAdminClient.GetAsync("/admin")).StatusCode);
    }

    [Fact]
    public async Task CookieUsesAFixedTwelveHourLifetime()
    {
        using var dataRoot = new TestDataRoot();
        var clock = new MutableTimeProvider(DateTimeOffset.Parse("2030-01-02T03:04:05Z"));
        await using var host = new ManagementHost(dataRoot.Path, CiKey, TotpSecret, clock);
        using var client = CreateClient(host);
        var token = await GetAntiforgeryTokenAsync(client);
        var login = await PostLoginAsync(client, token, GenerateTotpCode(TotpSecret, clock.GetUtcNow()));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        clock.Advance(TimeSpan.FromHours(11));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin")).StatusCode);

        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/admin")).StatusCode);
    }

    [Fact]
    public async Task TotpRejectsExpiredCodesAndPersistsSessionAndReplayAcrossRestart()
    {
        using var dataRoot = new TestDataRoot();
        var now = DateTimeOffset.UtcNow;
        var clock = new MutableTimeProvider(now);
        string adminCookie;
        var currentCode = GenerateTotpCode(TotpSecret, now);

        await using (var firstHost = new ManagementHost(dataRoot.Path, CiKey, TotpSecret, clock))
        {
            using var client = CreateClient(firstHost);
            var token = await GetAntiforgeryTokenAsync(client);
            var expired = await PostLoginAsync(
                client,
                token,
                GenerateTotpCode(TotpSecret, now.AddMinutes(-2)));
            Assert.Equal("/admin/login?error=invalid", expired.Headers.Location?.OriginalString);

            var login = await PostLoginAsync(client, token, currentCode);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            adminCookie = GetCookie(login, "Distributish.Admin");
        }

        await using var secondHost = new ManagementHost(dataRoot.Path, CiKey, TotpSecret, clock);
        using var restoredClient = CreateClient(secondHost, handleCookies: false);
        restoredClient.DefaultRequestHeaders.Add("Cookie", adminCookie);
        Assert.Equal(HttpStatusCode.OK, (await restoredClient.GetAsync("/admin")).StatusCode);

        using var replayClient = CreateClient(secondHost);
        var replayToken = await GetAntiforgeryTokenAsync(replayClient);
        var replay = await PostLoginAsync(replayClient, replayToken, currentCode);
        Assert.Equal("/admin/login?error=invalid", replay.Headers.Location?.OriginalString);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> host, bool handleCookies = true)
    {
        return host.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = handleCookies
        });
    }

    private static string GetCookie(HttpResponseMessage response, string name)
    {
        var setCookie = response.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith($"{name}=", StringComparison.Ordinal));
        return setCookie.Split(';', 2)[0];
    }

    private static string GenerateTotpCode(string base32Secret, DateTimeOffset timestamp)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var normalized = base32Secret.TrimEnd('=').ToUpperInvariant();
        var secret = new List<byte>();
        var buffer = 0;
        var bits = 0;
        foreach (var character in normalized)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(character);
            bits += 5;
            if (bits >= 8)
            {
                secret.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
                buffer &= (1 << bits) - 1;
            }
        }

        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, timestamp.ToUnixTimeSeconds() / 30);
        var hash = HMACSHA1.HashData(secret.ToArray(), counter);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24)
            | (hash[offset + 1] << 16)
            | (hash[offset + 2] << 8)
            | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> GetAntiforgeryTokenAsync(HttpClient client, string path = "/admin/login")
    {
        var html = await client.GetStringAsync(path);
        var match = AntiforgeryTokenRegex().Match(html);
        Assert.True(match.Success, "The login page did not render an antiforgery token.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string token, string code)
    {
        return client.PostAsync(
            "/admin/session",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["code"] = code
            }));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryTokenRegex();

    private sealed class TestDataRoot : IDisposable
    {
        public TestDataRoot()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "Distributish.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public void Advance(TimeSpan duration) => utcNow += duration;
    }
}
