using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed class ReleaseManifests(DataRootOptions storage, ReleaseStorageSettings destinations, IConfiguration configuration,
    ILogger<ReleaseManifests> logger)
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static string Url(Guid releaseId, bool signature = false) =>
        $"/api/v1/releases/{releaseId}/manifest.{(signature ? "sig" : "json")}";

    internal string FilePath(Guid key, bool signature) =>
        Path.Combine(storage.ManifestsPath, $"{key:N}.{(signature ? "sig" : "json")}");

    private ECDsa? LoadKey()
    {
        var path = configuration["Distributish:SigningKeyPath"];
        if (string.IsNullOrWhiteSpace(path)) return null;
        var key = ECDsa.Create();
        try
        {
            var pem = File.ReadAllText(path);
            var fields = PemEncoding.Find(pem);
            if (pem[fields.Label] != "PRIVATE KEY") throw new CryptographicException();
            var der = Convert.FromBase64String(pem[fields.Base64Data]);
            try
            {
                key.ImportPkcs8PrivateKey(der, out var consumed);
                if (consumed != der.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
                    throw new CryptographicException();
            }
            finally { CryptographicOperations.ZeroMemory(der); }
            return key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or CryptographicException or FormatException or NotSupportedException)
        {
            key.Dispose();
            return null;
        }
    }

    internal void Sign(ReleaseDraft release, ReleaseArtifact full, IReadOnlyList<CompatibleInstaller>? installers,
        IReadOnlyList<PatchView>? patches)
    {
        using var key = LoadKey() ?? throw new ManagementConflictException("A valid release signing key is required.");
        Persist(key, release, full, installers, patches);
    }

    private void Persist(ECDsa key, ReleaseDraft release, ReleaseArtifact full,
        IReadOnlyList<CompatibleInstaller>? installers, IReadOnlyList<PatchView>? patches)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version = 1, release_id = release.Id, kind = release.ResourceVersion == null ? "installer" : "resource",
            app_id = release.AppId, channel = release.ChannelId, release.Platform, release.Architecture,
            build = release.ResourceVersion == null ? (long?)release.Build : null,
            release.RuntimeVersion, release.ResourceVersion,
            compatible_installers = installers?.Select(i => new { release_id = i.InstallerReleaseId, i.Build }),
            full = FileEntry(UploadManagementService.ToView(full)),
            patches = patches?.Select(p => new { p.Source.SourceVersion, p.Source.SourceSha256, p.Source.Format,
                target_version = release.ResourceVersion, file = FileEntry(p.Artifact) })
        }, ManifestJson);
        var signature = key.SignData(json, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var fileKey = Guid.NewGuid();
        WriteDurably(FilePath(fileKey, false), json);
        WriteDurably(FilePath(fileKey, true), signature);
        release.ManifestKey = fileKey;
    }

    private static object FileEntry(ArtifactView file) =>
        new { file.Id, url = $"/api/v1/artifacts/{file.Id}/download", file.FileName, file.Length, file.Sha256 };

    private static void WriteDurably(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    internal async Task MaintainAsync(DistributishDbContext db, CancellationToken ct)
    {
        using var key = LoadKey();
        if (key != null)
        {
            var legacyIds = await db.Releases.AsNoTracking().Where(r => !r.IsDiscarded && r.PublishedAtUtc != null
                && r.ResourceVersion == null && r.CurrentArtifactId != null && r.ManifestKey == null).Select(r => r.Id).ToListAsync(ct);
            foreach (var id in legacyIds)
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var release = await db.Releases.SingleOrDefaultAsync(r => r.Id == id && !r.IsDiscarded
                    && r.ManifestKey == null, ct);
                if (release == null) continue;
                var full = await db.Artifacts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == release.CurrentArtifactId
                    && a.ReleaseId == id && a.IsAvailable, ct);
                if (full == null) continue;
                try
                {
                    if (!await destinations.IsReadyAsync(full, storage, ct)) continue;
                    Persist(key, release, full, null, null);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || S3Bucket.IsFailure(ex, ct))
                {
                    logger.LogWarning("Could not sign retained installer {ReleaseId} ({ErrorType}). Will retry.", id, ex.GetType().Name);
                }
                finally { db.ChangeTracker.Clear(); }
            }
        }

        // Writers create the files while holding the same SQLite write lock. Orphans include
        // files flushed before an interrupted publish and files left by retired releases.
        await using var sweep = await db.Database.BeginTransactionAsync(ct);
        var keys = await db.Releases.AsNoTracking().Where(r => r.ManifestKey != null && (!r.IsDiscarded ||
            db.ReleaseHistory.Any(entry => entry.ReleaseId == r.Id && entry.Status == ReleaseHistoryStatus.Invalid)))
            .Select(r => r.ManifestKey!.Value).ToListAsync(ct);
        var keep = keys.ToHashSet();
        foreach (var path in Directory.EnumerateFiles(storage.ManifestsPath))
        {
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) && !keep.Contains(id))
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { logger.LogWarning(ex, "Could not reclaim manifest {ManifestKey}. Will retry.", id); }
            }
        }
        await sweep.CommitAsync(ct);
    }
}
