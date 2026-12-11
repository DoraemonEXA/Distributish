using System.Text.Json;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed class ArtifactInspectionService(
    IDbContextFactory<DistributishDbContext> dbFactory,
    DataRootOptions options,
    ReleaseStorageSettings destinations,
    TimeProvider timeProvider)
{
    private const int ReadBlockSize = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static bool SupportsFile(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() is ".apk" or ".exe";

    internal async Task<ArtifactInspectionView> InspectStoredAsync(
        string fileName,
        long length,
        string sha256,
        Guid? destinationId,
        string storageKey,
        string? validatedETag,
        CancellationToken cancellationToken)
    {
        try
        {
            InstallerInspection inspection;
            if (destinationId is Guid id)
            {
                using var bucket = await destinations.OpenAsync(id, cancellationToken);
                inspection = await InspectBucketAsync(
                    fileName, length, sha256, bucket, storageKey, validatedETag, cancellationToken);
            }
            else
            {
                var path = options.GetArtifactPath(storageKey);
                await using var reader = new FileInspectionReader(path, length);
                inspection = await InstallerInspector.InspectAsync(fileName, reader, cancellationToken);
            }
            return ToView(inspection, timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
            || S3Bucket.IsFailure(exception, cancellationToken))
        {
            return new ArtifactInspectionView(
                "failed", Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant(), "advisory",
                null, null, null, null, null, [], false,
                ["inspection_read_failed"],
                [], null, timeProvider.GetUtcNow());
        }
    }

    public async Task<DraftView> InspectCurrentArtifactAsync(
        Guid releaseId,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ReleaseArtifact artifact;
        await using (var readDb = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var release = await readDb.Releases.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == releaseId && !item.IsDiscarded, cancellationToken)
                ?? throw new ManagementNotFoundException("Release '{0}' was not found.", releaseId);
            if (release.PublishedAtUtc is not null)
                throw new ManagementConflictException("Published releases cannot be changed.", currentRevision: release.Revision);
            if (release.Revision != expectedRevision)
                throw new ManagementConflictException("The release changed after revision {0}.", [expectedRevision], currentRevision: release.Revision);
            if (release.ActiveUploadSessionId is not null)
                throw new ManagementConflictException("Wait for or cancel the active upload before inspecting the current installer.", currentRevision: release.Revision);
            if (release.ResourceVersion is not null || release.CurrentArtifactId is not Guid artifactId)
                throw new ManagementConflictException("This draft does not have a current installer to inspect.", currentRevision: release.Revision);
            artifact = await readDb.Artifacts.AsNoTracking().SingleAsync(item => item.Id == artifactId, cancellationToken);
            if (!SupportsFile(artifact.FileName) || Deserialize(artifact.InspectionJson) is { Status: not "failed" })
                return await UploadManagementService.BuildDraftViewAsync(readDb, release, cancellationToken);
        }

        var inspection = await InspectStoredAsync(
            artifact.FileName, artifact.Length, artifact.Sha256, artifact.DestinationId, artifact.StorageKey,
            validatedETag: null, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var current = await db.Releases.SingleOrDefaultAsync(item => item.Id == releaseId && !item.IsDiscarded, cancellationToken)
            ?? throw new ManagementNotFoundException("Release '{0}' was not found.", releaseId);
        if (current.PublishedAtUtc is not null || current.Revision != expectedRevision || current.ActiveUploadSessionId is not null
            || current.CurrentArtifactId != artifact.Id)
            throw new ManagementConflictException("The release changed after revision {0}.", [expectedRevision], currentRevision: current.Revision);
        var trackedArtifact = await db.Artifacts.SingleAsync(item => item.Id == artifact.Id, cancellationToken);
        inspection = await ApplySuggestionsAsync(db, current, inspection, preserveConcurrentDisplayVersion: false, null, cancellationToken);
        trackedArtifact.InspectionJson = JsonSerializer.Serialize(inspection, JsonOptions);
        current.Revision++;
        current.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await UploadManagementService.BuildDraftViewAsync(db, current, cancellationToken);
    }

    internal async Task<ArtifactInspectionView> ApplySuggestionsAsync(
        DistributishDbContext db,
        ReleaseDraft release,
        ArtifactInspectionView inspection,
        bool preserveConcurrentDisplayVersion,
        string? displayVersionAtUploadStart,
        CancellationToken cancellationToken)
    {
        if (inspection.Status != "detected" || release.ResourceVersion is not null)
            return inspection;

        var proposedPlatform = inspection.SuggestedPlatform ?? release.Platform;
        var proposedArchitecture = release.Architecture;
        var proposedBuild = release.Build;
        var proposedDisplayVersion = release.DisplayVersion;

        if (inspection.Format == "apk" && !inspection.IsSplit)
        {
            proposedArchitecture = inspection.SuggestedArchitecture ?? release.Architecture;
            proposedBuild = inspection.SuggestedBuild ?? release.Build;
        }
        if (inspection.SuggestedDisplayVersion is { Length: > 0 and <= 100 } display
            && (!preserveConcurrentDisplayVersion || release.DisplayVersion == displayVersionAtUploadStart))
            proposedDisplayVersion = display;

        var conflict = await db.Releases.AsNoTracking()
            .Where(item => item.Id != release.Id && !item.IsDiscarded && item.ResourceVersion == null
                && item.AppId == release.AppId && item.ChannelId == release.ChannelId
                && item.Platform == proposedPlatform && item.Architecture == proposedArchitecture
                && item.Build == proposedBuild)
            .Select(item => (Guid?)item.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (conflict is not null)
            return inspection with { ConflictReleaseId = conflict, AppliedChanges = [] };

        var changes = new List<ArtifactInspectionChangeView>(4);
        AddChange(changes, "platform", release.Platform, proposedPlatform);
        AddChange(changes, "architecture", release.Architecture, proposedArchitecture);
        AddChange(changes, "build", release.Build.ToString(System.Globalization.CultureInfo.InvariantCulture),
            proposedBuild.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddChange(changes, "displayVersion", release.DisplayVersion, proposedDisplayVersion);
        release.Platform = proposedPlatform;
        release.Architecture = proposedArchitecture;
        release.Build = proposedBuild;
        release.DisplayVersion = proposedDisplayVersion;
        return inspection with { AppliedChanges = changes, ConflictReleaseId = null };
    }

    internal static ArtifactInspectionView? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ArtifactInspectionView>(json, JsonOptions); }
        catch (JsonException) { return null; }
    }

    internal static string Serialize(ArtifactInspectionView inspection) => JsonSerializer.Serialize(inspection, JsonOptions);

    internal static async Task<InstallerInspection> InspectBucketAsync(
        string fileName,
        long length,
        string sha256,
        S3Bucket bucket,
        string storageKey,
        string? validatedETag,
        CancellationToken cancellationToken)
    {
        var head = await bucket.HeadAsync(storageKey, cancellationToken)
            ?? throw new IOException("The stored artifact is unavailable.");
        if (!S3Bucket.Matches(head, length, sha256)
            || validatedETag is not null && !StringComparer.Ordinal.Equals(validatedETag, head.ETag))
            throw new IOException("The stored artifact changed before inspection.");
        var reader = new BucketInspectionReader(bucket, storageKey, validatedETag ?? head.ETag, length);
        return await InstallerInspector.InspectAsync(fileName, reader, cancellationToken);
    }

    private static ArtifactInspectionView ToView(InstallerInspection inspection, DateTimeOffset now) => new(
        inspection.Status.ToString().ToLowerInvariant(), inspection.Format,
        inspection.Confidence.ToString().ToLowerInvariant(), inspection.SuggestedPlatform,
        inspection.SuggestedArchitecture, inspection.SuggestedBuild, inspection.SuggestedDisplayVersion,
        inspection.PackageId, inspection.SupportedAbis, inspection.IsSplit, inspection.Warnings,
        [], null, now);

    private static void AddChange(List<ArtifactInspectionChangeView> changes, string field, string before, string after)
    {
        if (!StringComparer.Ordinal.Equals(before, after)) changes.Add(new(field, before, after));
    }

    private sealed class FileInspectionReader : IInstallerInspectionReader, IAsyncDisposable
    {
        private readonly FileStream stream;
        internal FileInspectionReader(string path, long expectedLength)
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ReadBlockSize,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
            if (stream.Length != expectedLength)
            {
                stream.Dispose();
                throw new IOException("The artifact length changed.");
            }
        }
        public long Length => stream.Length;
        public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken) =>
            RandomAccess.ReadAsync(stream.SafeFileHandle, buffer, offset, cancellationToken);
        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }

    private sealed class BucketInspectionReader(S3Bucket bucket, string key, string etag, long length)
        : IInstallerInspectionReader
    {
        public long Length => length;
        public async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (offset < 0 || offset >= length || buffer.Length == 0) return 0;
            var count = (int)Math.Min(buffer.Length, length - offset);
            using var response = await bucket.ReadAsync(key, new ByteRange(offset, offset + count - 1), cancellationToken, etag);
            if (response.HttpStatusCode != System.Net.HttpStatusCode.PartialContent || response.ContentLength != count)
                throw new IOException("The object store returned an invalid byte range.");
            var total = 0;
            while (total < count)
            {
                var read = await response.ResponseStream.ReadAsync(buffer[total..count], cancellationToken);
                if (read == 0) break;
                total += read;
            }
            return total;
        }
    }
}
