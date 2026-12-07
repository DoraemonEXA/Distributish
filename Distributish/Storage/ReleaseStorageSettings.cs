using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

internal sealed class StorageSettingsException(string code, string? providerResult = null) : Exception(code)
{
    internal string? ProviderResult { get; } = providerResult;
}

internal sealed record DestinationView(Guid Id, string Provider, string Endpoint, string Bucket, bool Active, bool? DirectUploads, bool? DirectDownloads);

public sealed class ReleaseStorageSettings(IDbContextFactory<DistributishDbContext> factory,
    IDataProtectionProvider protection, IHostEnvironment environment)
{
    private readonly SemaphoreSlim corsWrites = new(1, 1);

    internal async Task<BucketCorsOrigins> ReadCorsOriginsAsync(Guid id, CancellationToken ct)
    {
        try
        {
            using var bucket = await OpenAsync(id, ct);
            return await bucket.ReadCorsOriginsAsync(ct);
        }
        catch (Exception ex) when (S3Bucket.IsFailure(ex, ct)) { throw new StorageSettingsException("credentials"); }
    }

    private IDataProtector Protector(Guid id) =>
        protection.CreateProtector("Distributish.S3Credentials.v1", id.ToString("N"));

    internal async Task<List<DestinationView>> ListAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.StorageDestinations.AsNoTracking().OrderByDescending(d => d.Active).ThenBy(d => d.Bucket)
            .Select(d => new DestinationView(d.Id, d.Provider, d.Endpoint, d.Bucket, d.Active, d.DirectUploads, d.DirectDownloads)).ToListAsync(ct);
    }

    internal async Task<S3Bucket> OpenAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var destination = await db.StorageDestinations.AsNoTracking().SingleAsync(d => d.Id == id, ct);
        return Open(destination);
    }

    private S3Bucket Open(StorageDestination destination)
    {
        var credentials = JsonSerializer.Deserialize<string[]>(Protector(destination.Id).Unprotect(destination.ProtectedCredentials))!;
        return new S3Bucket(destination, credentials[0], credentials[1]);
    }

    internal async Task SaveAsync(IFormCollection form, string requestOrigin, CancellationToken ct)
    {
        var action = form["action"].ToString();
        await using var db = await factory.CreateDbContextAsync(ct);
        if (action == "local")
        {
            await db.StorageDestinations.Where(d => d.Active).ExecuteUpdateAsync(s => s.SetProperty(d => d.Active, false), ct);
            return;
        }

        StorageDestination destination;
        var isNew = action == "create";
        if (isNew)
        {
            destination = NewDestination(form);
        }
        else
        {
            if (action is not ("activate" or "rotate" or "test" or "cors") || !Guid.TryParse(form["id"], out var id))
                throw new StorageSettingsException("fields");
            destination = await db.StorageDestinations.SingleOrDefaultAsync(d => d.Id == id, ct)
                ?? throw new StorageSettingsException("fields");
        }

        if (isNew || action == "rotate")
        {
            var access = form["accessKey"].ToString().Trim();
            var secret = form["secretKey"].ToString().Trim();
            if (access.Length is 0 or > 512 || secret.Length is 0 or > 1024) throw new StorageSettingsException("fields");
            destination.ProtectedCredentials = Protector(destination.Id).Protect(JsonSerializer.Serialize(new[] { access, secret }));
        }

        try
        {
            using var bucket = Open(destination);
            if (action == "cors")
            {
                if (!form.ContainsKey("allow-origins")) throw new StorageSettingsException("corsOrigin");
                await corsWrites.WaitAsync(ct);
                try { await bucket.SetCorsOriginsAsync(form["allow-origins"].ToString(), form["corsVersion"].ToString(), ct); }
                finally { corsWrites.Release(); }
                return;
            }
            await bucket.ProbeAsync(ct);
            if (action == "test")
            {
                // Keep the server-side capability result even when the separate browser CORS check fails.
                await db.SaveChangesAsync(ct);
                var unavailable = (destination.DirectUploads, destination.DirectDownloads) switch
                {
                    (false, false) => "directTransfers",
                    (false, _) => "directUpload",
                    (_, false) => "directDownload",
                    _ => null
                };
                if (unavailable != null) throw new StorageSettingsException(unavailable);
                try { await bucket.ProbeBrowserCorsAsync(requestOrigin, ct); }
                catch (BucketCorsException) { throw new StorageSettingsException("browserCors"); }
                catch (Exception ex) when (S3Bucket.IsFailure(ex, ct))
                { throw new StorageSettingsException("browserConnection"); }
                return;
            }
        }
        catch (Exception ex) when (S3Bucket.IsFailure(ex, ct)) { throw new StorageSettingsException("credentials"); }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (isNew || action == "activate")
        {
            await db.StorageDestinations.Where(d => d.Active).ExecuteUpdateAsync(s => s.SetProperty(d => d.Active, false), ct);
            destination.Active = true;
            if (isNew) db.StorageDestinations.Add(destination);
            else db.Entry(destination).Property(d => d.Active).IsModified = true;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private StorageDestination NewDestination(IFormCollection form)
    {
        var provider = form["provider"].ToString();
        var endpoint = form["endpoint"].ToString().Trim().TrimEnd('/');
        var bucket = form["bucket"].ToString().Trim();
        var region = form["region"].ToString().Trim();
        var style = form["style"].ToString();
        if (provider == "r2" && Regex.IsMatch(endpoint, "^[0-9a-fA-F]{32}$"))
            endpoint = $"https://{endpoint}.r2.cloudflarestorage.com";
        if (provider is "r2" or "railway") region = "auto";
        if (provider is not ("railway" or "r2" or "custom") || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback && environment.IsDevelopment())
            || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !Regex.IsMatch(bucket, @"^[a-z0-9][a-z0-9.\-]{1,61}[a-z0-9]$")
            || !Regex.IsMatch(region, "^[a-zA-Z0-9-]{1,64}$") || style is not ("path" or "virtual"))
            throw new StorageSettingsException("fields");
        return new StorageDestination
        {
            Id = Guid.NewGuid(), Provider = provider, Endpoint = uri.GetLeftPart(UriPartial.Authority),
            Bucket = bucket, Region = region, PathStyle = style == "path", ProtectedCredentials = string.Empty
        };
    }

    internal async Task<bool> IsReadyAsync(ReleaseArtifact artifact, DataRootOptions disk, CancellationToken ct)
    {
        if (artifact.DestinationId is not Guid id)
        {
            var file = new FileInfo(disk.GetArtifactPath(artifact.StorageKey));
            return file.Exists && file.Length == artifact.Length;
        }
        using var bucket = await OpenAsync(id, ct);
        return S3Bucket.Matches(await bucket.HeadAsync(artifact.StorageKey, ct), artifact.Length, artifact.Sha256);
    }
}
