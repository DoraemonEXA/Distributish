namespace Distributish.Storage;

public enum ReleaseHistoryStatus { Stale, Invalid, Deleted }

// This snapshot survives removal of the release and all its files.
public sealed class ReleaseHistoryEntry
{
    public Guid ReleaseId { get; set; }
    public required string AppId { get; set; }
    public required string ChannelId { get; set; }
    public required string Platform { get; set; }
    public required string Architecture { get; set; }
    public required string DisplayVersion { get; set; }
    public long Build { get; set; }
    public long? ResourceVersion { get; set; }
    public string? RuntimeVersion { get; set; }
    public ReleaseHistoryStatus Status { get; set; }
    public long? DeletedBuild { get; set; }
    public long ChangedUtcTicks { get; set; }
    public long ExpiresUtcTicks { get; set; }

    internal static ReleaseHistoryEntry Retire(ReleaseDraft release, ReleaseHistoryStatus status,
        DateTimeOffset now, long? deletedBuild = null)
    {
        release.IsDiscarded = true;
        release.Revision++;
        release.UpdatedAtUtc = now;
        var entry = new ReleaseHistoryEntry
        {
            ReleaseId = release.Id, AppId = release.AppId, ChannelId = release.ChannelId,
            Platform = release.Platform, Architecture = release.Architecture,
            DisplayVersion = release.DisplayVersion, Build = release.Build,
            ResourceVersion = release.ResourceVersion, RuntimeVersion = release.RuntimeVersion
        };
        entry.Transition(status, now, deletedBuild);
        return entry;
    }

    internal void Transition(ReleaseHistoryStatus status, DateTimeOffset now, long? deletedBuild = null)
    {
        Status = status;
        ChangedUtcTicks = now.UtcTicks;
        ExpiresUtcTicks = now.AddDays(7).UtcTicks;
        DeletedBuild = deletedBuild;
    }
}
