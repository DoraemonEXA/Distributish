namespace Distributish.Security;

public static class SecuritySchemes
{
    public const string Management = "Management";
    public const string AdminCookie = "AdminCookie";
    public const string CiBearer = "CiBearer";

    public const string CredentialFingerprintClaim = "distributish:credential-fingerprint";
    public const string CredentialGenerationClaim = "distributish:credential-generation";
}
