namespace Distributish.Storage;

public sealed class DistributionApp
{
    public required string Id { get; set; }
    public required string DisplayName { get; set; }
    public string? Description { get; set; }
    public string? ProjectLinks { get; set; }
    public bool IsPublicInStore { get; set; }
    public string? LogoStorageKey { get; set; }
    public long Revision { get; set; } = 1;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public List<DistributionChannel> Channels { get; set; } = [];
    public List<ReleaseDraft> Releases { get; set; } = [];
}

public sealed class DistributionChannel
{
    public required string AppId { get; set; }
    public required string Id { get; set; }
    public string? ParametersJson { get; set; }
    public long Revision { get; set; } = 1;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DistributionApp App { get; set; } = null!;
    public List<ReleaseDraft> Releases { get; set; } = [];
}

public sealed class ReleaseDraft
{
    public Guid Id { get; set; }
    public required string AppId { get; set; }
    public required string ChannelId { get; set; }
    public required string Platform { get; set; }
    public required string Architecture { get; set; }
    public required string DisplayVersion { get; set; }
    public long Build { get; set; }
    public long? ResourceVersion { get; set; }
    public string? RuntimeVersion { get; set; }
    public Guid? ManifestKey { get; set; }
    public string ReleaseNotes { get; set; } = string.Empty;
    public string? ExternalUrl { get; set; }
    public long Revision { get; set; } = 1;
    public bool IsDiscarded { get; set; }
    public Guid? CurrentArtifactId { get; set; }
    public string? ActiveUploadSessionId { get; set; }
    public DateTimeOffset? PublishedAtUtc { get; set; }
    public long? PublicationOrder { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DistributionApp App { get; set; } = null!;
    public DistributionChannel Channel { get; set; } = null!;
}

public sealed class PublishedInstallerTarget
{
    public required string AppId { get; set; }
    public required string ChannelId { get; set; }
    public required string Platform { get; set; }
    public required string Architecture { get; set; }
    public long HighestBuild { get; set; }
}

public sealed class ReleaseArtifact
{
    public Guid? DestinationId { get; set; }
    public Guid Id { get; set; }
    public Guid ReleaseId { get; set; }
    public required string SourceUploadSessionId { get; set; }
    public required string StorageKey { get; set; }
    public required string FileName { get; set; }
    public long Length { get; set; }
    public required string Sha256 { get; set; }
    public bool IsAvailable { get; set; } = true;
    public string? InspectionJson { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class UploadSession
{
    // Null for tus, empty until the bucket assigns a multipart upload ID.
    public string? MultipartId { get; set; }
    public string? SealedETag { get; set; }
    public Guid? DestinationId { get; set; }
    public long? PatchSourceVersion { get; set; }
    public string? PatchSourceSha256 { get; set; }
    public string? PatchFormat { get; set; }
    public required string Id { get; set; }
    public Guid ReleaseId { get; set; }
    public long ReleaseBuild { get; set; }
    public string? ReleaseDisplayVersion { get; set; }
    public long CreatedOrder { get; set; }
    public required string FileName { get; set; }
    public long DeclaredLength { get; set; }
    public required string DeclaredSha256 { get; set; }
    public long Offset { get; set; }
    public bool ContentCreated { get; set; }
    public required string Status { get; set; }
    public long ExpiresAtUtcTicks { get; set; }
    public string? FinalStorageKey { get; set; }
    public Guid? ArtifactId { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public int RetryCount { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class StorageDestination
{
    public bool? DirectUploads { get; set; }
    public bool? DirectDownloads { get; set; }
    public Guid Id { get; set; }
    public required string Provider { get; set; }
    public required string Endpoint { get; set; }
    public required string Bucket { get; set; }
    public required string Region { get; set; }
    public bool PathStyle { get; set; }
    public bool Active { get; set; }
    public required string ProtectedCredentials { get; set; }
}

public sealed class CompatibleInstaller
{
    public Guid ResourceReleaseId { get; set; }
    public Guid InstallerReleaseId { get; set; }
    public long Build { get; set; }
}

public sealed class ResourceWatermark
{
    public Guid InstallerReleaseId { get; set; }
    public required string RuntimeVersion { get; set; }
    public long HighestVersion { get; set; }
}

public sealed class ResourcePatch
{
    public Guid ReleaseId { get; set; }
    public long SourceVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public required string Format { get; set; }
    public Guid ArtifactId { get; set; }
}

public sealed class UsedTotpCode
{
    public long Id { get; set; }
    public required string CredentialFingerprint { get; set; }
    public long TimeStep { get; set; }
    public DateTimeOffset UsedAtUtc { get; set; }
}

public sealed class TotpCredentialState
{
    public int Id { get; set; } = 1;
    public string? CredentialFingerprint { get; set; }
    public Guid Generation { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
