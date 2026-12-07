using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Distributish.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Distributish.Tests;

public sealed partial class PublishingTests
{
    [Fact]
    public async Task CorsSaveIncludesProviderCompatibleMaxAgeAndPreservesUnrelatedRules()
    {
        await using var provider = await CorsProvider.StartAsync();
        await using var host = new ManagementHost(root, CiKey);
        using var admin = Anonymous(host);
        await SignInForStorage(admin);
        var destinationId = await SeedDestinationAsync(host, provider.Endpoint, "railway");

        var location = await PostStorage(admin, new()
        {
            ["action"] = "cors", ["id"] = destinationId.ToString(), ["corsVersion"] = "[]",
            ["allow-origins"] = "https://admin.example"
        });
        var html = WebUtility.HtmlDecode(await admin.GetStringAsync(location));

        Assert.Contains("Bucket CORS settings saved.", html);
        var rules = XDocument.Parse(provider.SavedDocument).Descendants().Where(e => e.Name.LocalName == "CORSRule").ToArray();
        Assert.Equal(2, rules.Length);
        Assert.Equal("https://other.example", Value(rules[0], "AllowedOrigin"));
        Assert.Equal("60", Value(rules[0], "MaxAgeSeconds"));
        Assert.Equal($"distributish-{destinationId:N}", Value(rules[1], "ID"));
        Assert.Equal("https://admin.example", Value(rules[1], "AllowedOrigin"));
        Assert.Equal(["GET", "PUT"], Values(rules[1], "AllowedMethod"));
        Assert.Equal("*", Value(rules[1], "AllowedHeader"));
        Assert.Equal("3000", Value(rules[1], "MaxAgeSeconds"));
        Assert.Equal(["GET", "PUT", "GET"], provider.Methods);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "AccessDenied", true)]
    [InlineData(HttpStatusCode.BadRequest, "InvalidRequest", true)]
    [InlineData(HttpStatusCode.BadRequest, "VendorSecretReason", false)]
    public async Task CorsWriteFailureShowsOnlySafeProviderDetails(
        HttpStatusCode providerStatus, string providerCode, bool showProviderCode)
    {
        await using var provider = await CorsProvider.StartAsync(providerStatus, providerCode);
        await using var host = new ManagementHost(root, CiKey);
        using var admin = Anonymous(host);
        await SignInForStorage(admin);
        var destinationId = await SeedDestinationAsync(host, provider.Endpoint, "custom");

        var location = await PostStorage(admin, new()
        {
            ["action"] = "cors", ["id"] = destinationId.ToString(), ["corsVersion"] = "[]",
            ["allow-origins"] = "https://admin.example"
        });
        var html = WebUtility.HtmlDecode(await admin.GetStringAsync(location));

        Assert.Contains("PutBucketCors", html);
        Assert.Contains($"HTTP {(int)providerStatus}", html);
        if (showProviderCode) Assert.Contains(providerCode, html);
        else Assert.DoesNotContain(providerCode, html);
        Assert.DoesNotContain(CorsProvider.ProviderMessage, location);
        Assert.DoesNotContain(CorsProvider.ProviderMessage, html);
        Assert.DoesNotContain("synthetic-access", html);
        Assert.DoesNotContain("synthetic-secret", html);
        Assert.Equal(["GET", "PUT", "GET"], provider.Methods);
    }

    private static string? Value(XElement rule, string name) =>
        rule.Elements().SingleOrDefault(e => e.Name.LocalName == name)?.Value;

    private static string[] Values(XElement rule, string name) =>
        rule.Elements().Where(e => e.Name.LocalName == name).Select(e => e.Value).ToArray();

    private static async Task<Guid> SeedDestinationAsync(ManagementHost host, string endpoint, string provider)
    {
        var id = Guid.NewGuid();
        var protectedCredentials = host.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Distributish.S3Credentials.v1", id.ToString("N"))
            .Protect(JsonSerializer.Serialize(new[] { "synthetic-access", "synthetic-secret" }));
        var factory = host.Services.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        db.StorageDestinations.Add(new StorageDestination
        {
            Id = id, Provider = provider, Endpoint = endpoint, Bucket = "private-test-bucket",
            Region = "us-east-1", PathStyle = true, ProtectedCredentials = protectedCredentials, Active = true
        });
        await db.SaveChangesAsync();
        return id;
    }

    private sealed class CorsProvider : IAsyncDisposable
    {
        internal const string ProviderMessage = "provider diagnostic with sensitive request context";
        private readonly WebApplication app;
        private readonly HttpStatusCode? failureStatus;
        private readonly string? failureCode;

        private CorsProvider(WebApplication app, HttpStatusCode? failureStatus, string? failureCode)
        {
            this.app = app;
            this.failureStatus = failureStatus;
            this.failureCode = failureCode;
        }

        internal string Endpoint { get; private set; } = string.Empty;
        internal string SavedDocument { get; private set; } = string.Empty;
        internal List<string> Methods { get; } = [];

        internal static async Task<CorsProvider> StartAsync(
            HttpStatusCode? failureStatus = null, string? failureCode = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var provider = new CorsProvider(app, failureStatus, failureCode);
            app.MapMethods("/{**path}", ["GET", "PUT"], provider.HandleAsync);
            await app.StartAsync();
            provider.Endpoint = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            return provider;
        }

        private async Task HandleAsync(HttpContext context)
        {
            Methods.Add(context.Request.Method);
            context.Response.ContentType = "application/xml";
            if (HttpMethods.IsGet(context.Request.Method))
            {
                await context.Response.WriteAsync("""
                    <CORSConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
                      <CORSRule><ID>other-app</ID><AllowedOrigin>https://other.example</AllowedOrigin><AllowedMethod>GET</AllowedMethod><MaxAgeSeconds>60</MaxAgeSeconds></CORSRule>
                    </CORSConfiguration>
                    """);
                return;
            }

            using var reader = new StreamReader(context.Request.Body);
            SavedDocument = await reader.ReadToEndAsync(context.RequestAborted);
            if (failureStatus is not null)
            {
                context.Response.StatusCode = (int)failureStatus;
                await context.Response.WriteAsync(
                    $"<Error><Code>{failureCode}</Code><Message>{ProviderMessage}</Message><RequestId>private-request-id</RequestId></Error>");
                return;
            }

            var rules = XDocument.Parse(SavedDocument).Descendants().Where(e => e.Name.LocalName == "CORSRule");
            if (rules.Any(r => !int.TryParse(Value(r, "MaxAgeSeconds"), out var age) || age <= 0))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("<Error><Code>InvalidArgument</Code><Message>MaxAgeSeconds must be positive</Message></Error>");
            }
        }

        public async ValueTask DisposeAsync() => await app.DisposeAsync();
    }
}
