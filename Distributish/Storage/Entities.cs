namespace Distributish.Storage;

public sealed class DistributionApp
{
    public required string Id { get; set; }
    public required string DisplayName { get; set; }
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
    public string ReleaseNotes { get; set; } = string.Empty;
    public long Revision { get; set; } = 1;
    public bool IsDiscarded { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DistributionApp App { get; set; } = null!;
    public DistributionChannel Channel { get; set; } = null!;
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
