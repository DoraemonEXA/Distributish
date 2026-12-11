using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Distributish.Storage;

public static class StorageSetup
{
    public static IServiceCollection AddDistributishStorage(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.AddSingleton(_ => CreateOptions(configuration, environment));
        services.TryAddSingleton(TimeProvider.System);
        services.AddDbContextFactory<DistributishDbContext>((provider, dbOptions) =>
        {
            var options = provider.GetRequiredService<DataRootOptions>();
            var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = options.DatabasePath,
                Cache = Microsoft.Data.Sqlite.SqliteCacheMode.Shared
            }.ToString();
            dbOptions.UseSqlite(connectionString);
        });
        services.AddScoped<ReleaseManagementService>();
        services.AddScoped<SiteBrandingService>();
        services.AddScoped<PublicationService>();
        services.AddSingleton<ReleaseManifests>();
        services.AddScoped<StorefrontService>();
        services.AddSingleton<ReleaseStorageSettings>();
        services.AddSingleton<UploadManagementService>();
        services.AddScoped<MultipartUploads>();
        services.AddSingleton<UploadMaintenanceSignal>();
        services.AddSingleton<UploadOperationLeases>();
        services.AddSingleton<UploadMaintenanceService>();
        services.AddSingleton<ArtifactInspectionService>();
        services.AddHostedService<UploadFinalizationWorker>();
        services.AddSingleton<LogoService>();
        return services;
    }

    public static async Task InitializeDistributishStorageAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var options = scope.ServiceProvider.GetRequiredService<DataRootOptions>();
        EnsureWritable(options);
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<DistributishDbContext>>();
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            throw new InvalidOperationException(
                $"Distributish storage could not be initialized at: {options.RootPath}",
                exception);
        }
    }

    internal static DataRootOptions CreateOptions(IConfiguration configuration, IHostEnvironment environment)
    {
        var configuredPath = configuration["Distributish:DataRoot"];
        var rootPath = string.IsNullOrWhiteSpace(configuredPath)
            ? GetDevelopmentDefault(environment)
            : configuredPath;

        if (!Path.IsPathFullyQualified(rootPath))
        {
            throw new InvalidOperationException($"Distributish data root must be an absolute path: {rootPath}");
        }

        rootPath = Path.GetFullPath(rootPath);
        if (IsInside(rootPath, environment.ContentRootPath))
        {
            throw new InvalidOperationException(
                $"Distributish data root must be outside the application directory: {rootPath}");
        }

        return new DataRootOptions { RootPath = rootPath };
    }

    private static string GetDevelopmentDefault(IHostEnvironment environment)
    {
        if (!environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "Distributish:DataRoot must be configured with an absolute path outside the application directory.");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Distributish",
            "dev");
    }

    private static void EnsureWritable(DataRootOptions options)
    {
        try
        {
            Directory.CreateDirectory(options.RootPath);
            Directory.CreateDirectory(options.LogosPath);
            Directory.CreateDirectory(options.KeysPath);
            Directory.CreateDirectory(options.UploadsPath);
            Directory.CreateDirectory(options.ArtifactsPath);
            Directory.CreateDirectory(options.ManifestsPath);
            VerifyUploadMove(options);
            var probePath = Path.Combine(options.RootPath, $".write-probe-{Guid.NewGuid():N}");
            using var probe = new FileStream(
                probePath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose);
            probe.WriteByte(0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Distributish data root cannot be initialized: {options.RootPath}",
                exception);
        }
    }

    private static void VerifyUploadMove(DataRootOptions options)
    {
        // Directory.Move refuses cross-volume moves even when a child of the data root is a mount point.
        var probe = Directory.CreateDirectory(Path.Combine(options.UploadsPath, $".move-probe-{Guid.NewGuid():N}"));
        try
        {
            probe.MoveTo(Path.Combine(options.ArtifactsPath, probe.Name));
        }
        catch (IOException error)
        {
            throw new IOException(
                $"Upload and artifact directories must support same-volume moves: {options.UploadsPath}, {options.ArtifactsPath}", error);
        }
        finally
        {
            probe.Delete();
        }
    }

    private static bool IsInside(string path, string parent)
    {
        var fullParent = Path.GetFullPath(parent)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var fullPath = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase);
    }
}
