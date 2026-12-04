using System.Net;
using System.Security.Cryptography;
using System.Text;
using Distributish.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Distributish.Tests;

public sealed partial class AuthTests
{
    private const string ConfiguredEnrollmentSecret = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";

    [Fact]
    public void InitializingCreatesAStableSecretAndRedisplaysItsQrCode()
    {
        using var dataRoot = new TestDataRoot();
        var configuration = CreateEnrollmentConfiguration(dataRoot.Path);
        var environment = new TestHostEnvironment();

        var first = RunEnrollment(configuration, environment);
        var secretPath = GetEnrollmentSecretPath(dataRoot.Path);
        Assert.Equal(0, first.ExitCode);
        Assert.True(File.Exists(secretPath));

        var secret = File.ReadAllText(secretPath).Trim();
        Assert.True(
            secret.Length == 32 && secret.All(character => character is >= 'A' and <= 'Z' or >= '2' and <= '7'),
            "The persisted secret was not a 20-byte Base32 value.");
        AssertQrOnly(first, secret);

        var second = RunEnrollment(configuration, environment);
        Assert.Equal(0, second.ExitCode);
        Assert.True(
            string.Equals(secret, File.ReadAllText(secretPath).Trim(), StringComparison.Ordinal),
            "A repeated initialization changed the persisted secret.");
        AssertSameQrOutput(first.Output, second.Output);
        AssertQrOnly(second, secret);
    }

    [Fact]
    public async Task ConcurrentInitializationsConvergeOnOneSecret()
    {
        using var dataRoot = new TestDataRoot();
        var environment = new TestHostEnvironment();
        using var ready = new ManualResetEventSlim();
        const int workerCount = 6;
        var tasks = Enumerable.Range(0, workerCount).Select(_ => Task.Run(() =>
        {
            ready.Wait();
            return RunEnrollment(CreateEnrollmentConfiguration(dataRoot.Path), environment);
        })).ToArray();

        ready.Set();
        var results = await Task.WhenAll(tasks);
        var secret = File.ReadAllText(GetEnrollmentSecretPath(dataRoot.Path)).Trim();

        foreach (var result in results)
        {
            Assert.Equal(0, result.ExitCode);
            AssertQrOnly(result, secret);
            AssertSameQrOutput(results[0].Output, result.Output);
        }
        Assert.True(
            secret.Length == 32 && secret.All(character => character is >= 'A' and <= 'Z' or >= '2' and <= '7'),
            "Concurrent initialization did not persist a 20-byte Base32 value.");
    }

    [Fact]
    public void ExplicitConfigurationWinsWithoutWritingOrReplacingTheFile()
    {
        using var dataRoot = new TestDataRoot();
        var secretPath = GetEnrollmentSecretPath(dataRoot.Path);
        var configuration = CreateEnrollmentConfiguration(dataRoot.Path, ConfiguredEnrollmentSecret);

        var first = RunEnrollment(configuration, new TestHostEnvironment());
        Assert.Equal(0, first.ExitCode);
        Assert.False(File.Exists(secretPath));

        Directory.CreateDirectory(Path.GetDirectoryName(secretPath)!);
        const string fileSecret = "KRSXG5DSNFXGOIDBKRSXG5DSNFXGOIDB";
        File.WriteAllText(secretPath, fileSecret);
        var second = RunEnrollment(configuration, new TestHostEnvironment());
        var third = RunEnrollment(configuration, new TestHostEnvironment());

        Assert.Equal(0, second.ExitCode);
        Assert.Equal(0, third.ExitCode);
        AssertSameQrOutput(first.Output, second.Output);
        AssertSameQrOutput(second.Output, third.Output);
        AssertQrOnly(first, ConfiguredEnrollmentSecret);
        AssertQrOnly(second, ConfiguredEnrollmentSecret);
        Assert.False(first.Output.Contains(fileSecret, StringComparison.Ordinal), "Enrollment output exposed the ignored file secret.");
        Assert.True(
            CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(fileSecret)),
                SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(secretPath)))),
            "Explicit configuration replaced the stored fallback secret.");
    }

    [Fact]
    public void ExplicitEmptyConfigurationDisablesInitialization()
    {
        using var dataRoot = new TestDataRoot();
        var configuration = CreateEnrollmentConfiguration(dataRoot.Path, string.Empty);

        var result = RunEnrollment(configuration, new TestHostEnvironment());

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(GetEnrollmentSecretPath(dataRoot.Path)));
        Assert.False(result.Output.Contains("otpauth://", StringComparison.OrdinalIgnoreCase), "Disabled enrollment exposed a provisioning URI.");
        Assert.NotEmpty(result.Error);
    }

    [Fact]
    public async Task AFileBackedSecretCanAuthenticateAfterRestart()
    {
        using var dataRoot = new TestDataRoot();
        var configuration = CreateEnrollmentConfiguration(dataRoot.Path);
        Assert.Equal(0, RunEnrollment(configuration, new TestHostEnvironment()).ExitCode);
        var secret = File.ReadAllText(GetEnrollmentSecretPath(dataRoot.Path)).Trim();

        string cookie;
        await using (var firstHost = new FileBackedManagementHost(dataRoot.Path))
        using (var firstClient = CreateClient(firstHost))
        {
            var token = await GetAntiforgeryTokenAsync(firstClient);
            var missingCode = await PostLoginAsync(firstClient, token, "");
            Assert.Equal("/admin/login?error=invalid", missingCode.Headers.Location?.OriginalString);
            var firstLogin = await PostLoginAsync(
                firstClient,
                token,
                GenerateTotpCode(secret, DateTimeOffset.UtcNow));
            Assert.Equal(HttpStatusCode.Redirect, firstLogin.StatusCode);
            cookie = GetCookie(firstLogin, "Distributish.Admin");
        }

        await using var secondHost = new FileBackedManagementHost(dataRoot.Path);
        using var restoredClient = CreateClient(secondHost, handleCookies: false);
        restoredClient.DefaultRequestHeaders.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await restoredClient.GetAsync("/admin")).StatusCode);
    }

    private static (int ExitCode, string Output, string Error) RunEnrollment(
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = AdminTotpEnrollmentCommand.Run(configuration, environment, output, error);
        return (exitCode, output.ToString(), error.ToString());
    }

    private static void AssertQrOnly((int ExitCode, string Output, string Error) result, string secret)
    {
        Assert.True(result.Output.Contains('▀'), "Enrollment output did not contain terminal QR modules.");
        Assert.False(result.Output.Contains(secret, StringComparison.Ordinal), "Enrollment output exposed the raw secret.");
        Assert.False(result.Error.Contains(secret, StringComparison.Ordinal), "Enrollment error output exposed the raw secret.");
        Assert.False(result.Output.Contains("otpauth://", StringComparison.OrdinalIgnoreCase), "Enrollment output exposed the provisioning URI.");
        Assert.False(result.Error.Contains("otpauth://", StringComparison.OrdinalIgnoreCase), "Enrollment error output exposed the provisioning URI.");
    }

    private static void AssertSameQrOutput(string expected, string actual)
    {
        Assert.True(
            CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
                SHA256.HashData(Encoding.UTF8.GetBytes(actual))),
            "Enrollment rendered a different QR code for the same credential.");
    }

    private static ConfigurationManager CreateEnrollmentConfiguration(string dataRoot, string? secret = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Distributish:DataRoot"] = dataRoot
        };
        if (secret is not null)
        {
            values["Distributish:AdminTotpSecret"] = secret;
        }

        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(values);
        return configuration;
    }

    private static string GetEnrollmentSecretPath(string dataRoot) =>
        Path.Combine(dataRoot, "secrets", "admin-totp.secret");

    private sealed class FileBackedManagementHost(string dataRoot) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Distributish:DataRoot"] = dataRoot,
                    ["Distributish:AdminTotpSecret"] = null
                }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseEnvironment("Development");
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Distributish.Tests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
