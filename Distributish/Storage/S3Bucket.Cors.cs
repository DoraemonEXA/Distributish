using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;

namespace Distributish.Storage;

internal sealed record BucketCorsOrigins(List<string> Origins)
{
    public string Version => JsonSerializer.Serialize(Origins);
}

internal sealed partial class S3Bucket
{
    private string CorsRuleId => $"distributish-{destination.Id:N}";

    private async Task<List<CORSRule>> ReadCorsRulesAsync(CancellationToken ct)
    {
        try
        {
            var response = await client.GetCORSConfigurationAsync(destination.Bucket, ct);
            return response.Configuration?.Rules ?? [];
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.ErrorCode == "NoSuchCORSConfiguration")
        {
            return [];
        }
        catch (Exception ex) when (IsFailure(ex, ct)) { throw new StorageSettingsException("corsRead"); }
    }

    private BucketCorsOrigins OriginsOf(List<CORSRule> rules) =>
        new(rules.Find(rule => rule.Id == CorsRuleId)?.AllowedOrigins ?? []);

    internal async Task<BucketCorsOrigins> ReadCorsOriginsAsync(CancellationToken ct) =>
        OriginsOf(await ReadCorsRulesAsync(ct));

    internal async Task SetCorsOriginsAsync(string input, string expectedVersion, CancellationToken ct)
    {
        var origins = new List<string>();
        foreach (var value in input.Split(['\r', '\n', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Regex.IsMatch(value, @"\Ahttps?://[^/?#@*\\\s]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
                || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
                throw new StorageSettingsException("corsOrigin");
            var origin = new UriBuilder(uri) { Host = uri.IdnHost }.Uri.GetLeftPart(UriPartial.Authority);
            if (!origins.Contains(origin, StringComparer.Ordinal)) origins.Add(origin);
        }
        // PutBucketCors replaces the document. Read the current rules just before writing it.
        var rules = await ReadCorsRulesAsync(ct);
        var current = OriginsOf(rules);
        if (current.Version != expectedVersion) throw new StorageSettingsException("corsConflict");
        var index = rules.FindIndex(rule => rule.Id == CorsRuleId);
        if (origins.Count == 0)
        {
            if (index < 0) return;
            rules.RemoveAt(index);
        }
        else
        {
            var rule = new CORSRule
            {
                Id = CorsRuleId, AllowedOrigins = origins, AllowedMethods = ["GET", "PUT"], AllowedHeaders = ["*"],
                // Railway's Tigris storage requires a positive preflight cache lifetime.
                MaxAgeSeconds = 3000
            };
            if (index < 0) rules.Add(rule);
            else rules[index] = rule;
        }
        try
        {
            if (rules.Count == 0) await client.DeleteCORSConfigurationAsync(destination.Bucket, ct);
            else await client.PutCORSConfigurationAsync(destination.Bucket, new CORSConfiguration { Rules = rules }, ct);
        }
        catch (AmazonS3Exception ex) when ((int)ex.StatusCode is >= 100 and <= 599)
        {
            var operation = rules.Count == 0 ? "DeleteBucketCors" : "PutBucketCors";
            var result = $"{operation} · HTTP {(int)ex.StatusCode}";
            // Provider messages can echo signed request details. Report only recognized S3 codes.
            if (ex.ErrorCode is "AccessDenied" or "InvalidAccessKeyId" or "SignatureDoesNotMatch"
                or "InvalidArgument" or "InvalidRequest" or "MalformedXML" or "MissingContentMD5"
                or "InvalidDigest" or "BadDigest" or "NotImplemented" or "NoSuchBucket" or "SlowDown")
                result += $" · {ex.ErrorCode}";
            throw new StorageSettingsException(ex.ErrorCode == "AccessDenied" ? "corsWriteDenied" : "corsWrite", result);
        }
        catch (Exception ex) when (IsFailure(ex, ct)) { throw new StorageSettingsException("corsWriteConnection"); }
    }
}
