using System.Security.Cryptography;
using System.Text;

namespace Distributish.Security;

internal static class CredentialFingerprint
{
    public static string For(string credential)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)));
    }
}
