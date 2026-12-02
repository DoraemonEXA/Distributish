namespace Distributish.Security;

public sealed class DistributishSecurityOptions
{
    public const string SectionName = "Distributish";

    public string? AdminTotpSecret { get; set; }

    public string? CiKey { get; set; }
}
