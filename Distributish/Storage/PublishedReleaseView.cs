namespace Distributish.Storage;

public sealed record PublishedReleaseView(
    Guid Id,
    string AppId,
    string ChannelId,
    string Platform,
    string Architecture,
    string DisplayVersion,
    long Build,
    string ReleaseNotes,
    DateTimeOffset PublishedAtUtc,
    ArtifactView Artifact,
    long? ResourceVersion = null,
    string? RuntimeVersion = null)
{
    public string ReleaseUrl => ResourceVersion == null ? $"/releases/{Id}" : ReleaseManifests.Url(Id);
    public string DownloadUrl => $"/api/v1/artifacts/{Artifact.Id}/download";

    internal static PublishedReleaseView From(ReleaseDraft release, ReleaseArtifact artifact) => new(
        release.Id, release.AppId, release.ChannelId, release.Platform, release.Architecture,
        release.DisplayVersion, release.Build, release.ReleaseNotes, release.PublishedAtUtc!.Value,
        UploadManagementService.ToView(artifact), release.ResourceVersion, release.RuntimeVersion);
}

public sealed record StoreAppView(string Id, string DisplayName, IReadOnlyList<PublishedReleaseView> Releases)
{
    public string LogoUrl => $"/api/v1/apps/{Id}/logo";
}

public sealed record StoreReleaseView(string AppName, PublishedReleaseView Release);
