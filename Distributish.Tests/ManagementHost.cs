using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Security.Cryptography;

namespace Distributish.Tests;

internal sealed class ManagementHost(
    string dataRoot,
    string? ciKey = null,
    string? adminTotpSecret = null,
    TimeProvider? timeProvider = null,
    Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
{
    private readonly TestSettings configuration = CreateConfiguration(dataRoot, ciKey, adminTotpSecret);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // Apply the disposable host settings after the development configuration providers.
        builder.ConfigureAppConfiguration((_, config) => config.Add(configuration));
        if (timeProvider is not null)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(timeProvider);
            });
        }
        if (configureServices is not null)
            builder.ConfigureServices(configureServices);
    }

    public void SetConfiguration(string key, string? value) => configuration.Update(key, value ?? string.Empty);

    private static TestSettings CreateConfiguration(
        string dataRoot,
        string? ciKey,
        string? adminTotpSecret)
    {
        var signingKeyPath = Path.Combine(dataRoot, "test-signing.pem");
        if (Directory.Exists(dataRoot) && !File.Exists(signingKeyPath))
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllText(signingKeyPath, key.ExportPkcs8PrivateKeyPem());
        }
        return new TestSettings(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Distributish:DataRoot"] = dataRoot,
            ["Distributish:SigningKeyPath"] = signingKeyPath,
            ["Distributish:CiKey"] = ciKey ?? string.Empty,
            ["Distributish:AdminTotpSecret"] = adminTotpSecret ?? string.Empty
        });
    }

    // A chained configuration provider treats an explicitly empty setting as absent.
    // Register the fixture's provider directly so disabling a key also masks developer secrets.
    private sealed class TestSettings : ConfigurationProvider, IConfigurationSource
    {
        public TestSettings(Dictionary<string, string?> settings) => Data = settings;
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public void Update(string key, string value)
        {
            Set(key, value);
            OnReload();
        }
    }
}
