using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Distributish.Tests;

internal sealed class ManagementHost(
    string dataRoot,
    string? ciKey = null,
    string? adminTotpSecret = null,
    TimeProvider? timeProvider = null,
    Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
{
    private readonly ConfigurationManager configuration = CreateConfiguration(dataRoot, ciKey, adminTotpSecret);

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(config => config.AddConfiguration(configuration));
        return base.CreateHost(builder);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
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

    public void SetConfiguration(string key, string? value)
    {
        configuration[key] = value ?? string.Empty;
        ((IConfigurationRoot)configuration).Reload();
    }

    private static ConfigurationManager CreateConfiguration(
        string dataRoot,
        string? ciKey,
        string? adminTotpSecret)
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Distributish:DataRoot"] = dataRoot,
            ["Distributish:CiKey"] = ciKey ?? string.Empty,
            ["Distributish:AdminTotpSecret"] = adminTotpSecret ?? string.Empty
        });
        return configuration;
    }
}
