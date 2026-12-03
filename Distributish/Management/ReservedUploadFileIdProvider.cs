using System.Text;
using tusdotnet.Interfaces;

namespace Distributish.Management;

internal sealed class ReservedUploadFileIdProvider : ITusFileIdProvider
{
    private const string SessionIdKey = "sessionId";

    public Task<string> CreateId(string uploadMetadata)
    {
        if (!TryReadSessionId(uploadMetadata, out var sessionId))
        {
            throw new InvalidOperationException("Upload-Metadata must contain a valid sessionId.");
        }

        return Task.FromResult(sessionId);
    }

    public Task<bool> ValidateId(string fileId) =>
        Task.FromResult(Guid.TryParseExact(fileId, "N", out _));

    internal static bool TryReadSessionId(string uploadMetadata, out string sessionId)
    {
        sessionId = string.Empty;
        foreach (var item in uploadMetadata.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = item.IndexOf(' ');
            var key = separator < 0 ? item : item[..separator];
            if (!string.Equals(key, SessionIdKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (separator < 0)
            {
                return false;
            }

            try
            {
                var value = Encoding.UTF8.GetString(Convert.FromBase64String(item[(separator + 1)..]));
                if (Guid.TryParseExact(value, "N", out var id))
                {
                    sessionId = id.ToString("N");
                    return true;
                }
            }
            catch (FormatException)
            {
                return false;
            }
        }

        return false;
    }
}
