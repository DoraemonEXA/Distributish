namespace Distributish.Storage;

public sealed record CreateAppRequest(string Id, string DisplayName, bool IsPublicInStore = false,
    string? Description = null, string[]? ProjectLinks = null);
public sealed record UpdateAppRequest(string DisplayName, long ExpectedRevision, bool? IsPublicInStore = null,
    string? Description = null, string[]? ProjectLinks = null);
public sealed record CreateChannelRequest(string Id);
public sealed record CreateDraftRequest(
    string AppId,
    string ChannelId,
    string Platform,
    string Architecture,
    string DisplayVersion,
    long Build,
    string? ReleaseNotes = null,
    string? ExternalUrl = null);
public sealed record UpdateDraftRequest(
    string DisplayVersion,
    long Build,
    string? ReleaseNotes,
    long ExpectedRevision,
    string? ExternalUrl = null,
    string? Platform = null,
    string? Architecture = null);
public sealed record CreateUploadRequest(
    string FileName,
    long Length,
    string Sha256,
    long? Build = null,
    long? ResourceVersion = null,
    PatchSource? Patch = null,
    bool PreferDirect = false,
    string? Platform = null,
    string? Architecture = null);

public sealed record PatchSource(long SourceVersion, string SourceSha256, string Format);
public sealed record PatchView(PatchSource Source, ArtifactView Artifact);
public sealed record InstallerOption(Guid Id, long Build, string DisplayVersion);
public sealed record InstallerSelection(long ExpectedRevision, Guid[] InstallerIds);
public sealed record UpdateResourceRequest(long ResourceVersion, string? ReleaseNotes, long ExpectedRevision);
public sealed record ResourceDraftRequest(string AppId, string ChannelId, string Platform, string Architecture,
    long ResourceVersion, string RuntimeVersion, string? ReleaseNotes = null);

public sealed record AppView(
    string Id,
    string DisplayName,
    long Revision,
    string LogoUrl,
    IReadOnlyList<string> Channels,
    bool IsPublicInStore,
    string? Description,
    IReadOnlyList<string> ProjectLinks);
public sealed record DraftView(
    Guid Id,
    string AppId,
    string ChannelId,
    string Platform,
    string Architecture,
    string DisplayVersion,
    long Build,
    string ReleaseNotes,
    long Revision,
    ArtifactView? CurrentArtifact = null,
    UploadSessionView? ActiveUpload = null,
    UploadSessionView? LastUpload = null,
    long? ResourceVersion = null,
    string? RuntimeVersion = null,
    IReadOnlyList<CompatibleInstaller>? CompatibleInstallers = null,
    IReadOnlyList<PatchView>? Patches = null,
    string? ExternalUrl = null);
public sealed record ArtifactView(
    Guid Id,
    string FileName,
    long Length,
    string Sha256,
    ArtifactInspectionView? Inspection = null);
public sealed record ArtifactInspectionChangeView(string Field, string Before, string After);
public sealed record ArtifactInspectionView(
    string Status,
    string Format,
    string Confidence,
    string? SuggestedPlatform,
    string? SuggestedArchitecture,
    long? SuggestedBuild,
    string? SuggestedDisplayVersion,
    string? PackageId,
    IReadOnlyList<string> SupportedAbis,
    bool IsSplit,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<ArtifactInspectionChangeView> AppliedChanges,
    Guid? ConflictReleaseId,
    DateTimeOffset InspectedAtUtc);
public sealed record InspectArtifactRequest(long ExpectedRevision);
public sealed record UploadSessionView(
    string Id,
    Guid ReleaseId,
    string FileName,
    long DeclaredLength,
    string DeclaredSha256,
    long Offset,
    string Status,
    DateTimeOffset ExpiresAtUtc,
    string? ErrorCode,
    string? ErrorMessage,
    ArtifactView? Artifact,
    string? ResourceUrl,
    PatchSource? Patch = null,
    bool Direct = false,
    bool Sealed = false);
public sealed record LogoContent(byte[] Bytes, string ContentType, string ETag);

public class ManagementException : Exception
{
    public ManagementException(string messageFormat, params object?[] formatArguments)
        : base(FormatMessage(messageFormat, formatArguments))
    {
        MessageFormat = messageFormat;
        FormatArguments = formatArguments.ToArray();
    }

    public string MessageFormat { get; }
    public IReadOnlyList<object?> FormatArguments { get; }

    private static string FormatMessage(string messageFormat, object?[] formatArguments) =>
        formatArguments.Length == 0
            ? messageFormat
            : string.Format(System.Globalization.CultureInfo.InvariantCulture, messageFormat, formatArguments);
}

public sealed class ManagementValidationException(string messageFormat, params object?[] formatArguments)
    : ManagementException(messageFormat, formatArguments);

public sealed class ManagementNotFoundException(string messageFormat, params object?[] formatArguments)
    : ManagementException(messageFormat, formatArguments);

internal sealed class DirectUploadUnavailableException : Exception;

public sealed class ManagementConflictException : ManagementException
{
    public ManagementConflictException(
        string message,
        Guid? existingReleaseId = null,
        long? currentRevision = null,
        long? highestPublishedBuild = null)
        : base(message)
    {
        ExistingReleaseId = existingReleaseId;
        CurrentRevision = currentRevision;
        HighestPublishedBuild = highestPublishedBuild;
    }

    public ManagementConflictException(
        string messageFormat,
        object?[] formatArguments,
        Guid? existingReleaseId = null,
        long? currentRevision = null,
        long? highestPublishedBuild = null)
        : base(messageFormat, formatArguments)
    {
        ExistingReleaseId = existingReleaseId;
        CurrentRevision = currentRevision;
        HighestPublishedBuild = highestPublishedBuild;
    }

    public Guid? ExistingReleaseId { get; }
    public long? CurrentRevision { get; }
    public long? HighestPublishedBuild { get; }
}
