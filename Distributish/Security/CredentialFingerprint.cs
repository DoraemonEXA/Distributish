using System.Security.Cryptography;
using System.Text;

namespace Distributish.Security;

internal static class CredentialFingerprint
{
    // Distinct from every hex-encoded TOTP fingerprint so the same session rotation rules apply.
    public const string DevelopmentWithoutTotp = "development-without-totp";

    public static string For(string credential)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)));
    }
}
