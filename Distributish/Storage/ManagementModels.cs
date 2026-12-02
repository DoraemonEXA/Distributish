namespace Distributish.Storage;

public sealed record CreateAppRequest(string Id, string DisplayName);
public sealed record UpdateAppRequest(string DisplayName, long ExpectedRevision);
public sealed record CreateChannelRequest(string Id);
public sealed record CreateDraftRequest(
    string AppId,
    string ChannelId,
    string Platform,
    string Architecture,
    string DisplayVersion,
    long Build,
    string? ReleaseNotes = null);
public sealed record UpdateDraftRequest(
    string DisplayVersion,
    long Build,
    string? ReleaseNotes,
    long ExpectedRevision);

public sealed record AppView(
    string Id,
    string DisplayName,
    long Revision,
    string LogoUrl,
    IReadOnlyList<string> Channels);
public sealed record DraftView(
    Guid Id,
    string AppId,
    string ChannelId,
    string Platform,
    string Architecture,
    string DisplayVersion,
    long Build,
    string ReleaseNotes,
    long Revision);
public sealed record LogoContent(byte[] Bytes, string ContentType, string ETag);

public class ManagementException(string message) : Exception(message);
public sealed class ManagementValidationException(string message) : ManagementException(message);
public sealed class ManagementNotFoundException(string message) : ManagementException(message);
public sealed class ManagementConflictException(
    string message,
    Guid? existingReleaseId = null,
    long? currentRevision = null) : ManagementException(message)
{
    public Guid? ExistingReleaseId { get; } = existingReleaseId;
    public long? CurrentRevision { get; } = currentRevision;
}
