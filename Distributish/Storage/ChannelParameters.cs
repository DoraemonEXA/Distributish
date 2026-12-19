using System.Text;
using System.Text.Json;

namespace Distributish.Storage;

public sealed record ChannelParametersView(long Revision, JsonElement Parameters);
public sealed record UpdateChannelParametersRequest(long ExpectedRevision, JsonElement Parameters);

public static class ChannelParameters
{
    public const int MaxBytes = 16 * 1024;
    public const string MinAppBuild = "min_app_build";
    public const string MinResourceVersion = "min_resource_version";

    // Enumerate the original object so duplicate keys cannot silently overwrite earlier values.
    internal static string? ValidateAndSerialize(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ManagementValidationException("Parameters must be a JSON object.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in parameters.EnumerateObject())
        {
            var name = property.Name;
            if (string.IsNullOrWhiteSpace(name))
                throw new ManagementValidationException("Parameter names cannot be blank.");
            if (!names.Add(name))
                throw new ManagementValidationException("Parameter '{0}' occurs more than once.", name);

            var value = property.Value;
            var boolean = value.ValueKind is JsonValueKind.True or JsonValueKind.False;
            var integer = value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _);
            if (!integer && name is MinAppBuild or MinResourceVersion)
                throw new ManagementValidationException("Parameter '{0}' must be an integer.", name);
            if (!boolean && !integer && value.ValueKind != JsonValueKind.String)
                throw new ManagementValidationException("Parameter '{0}' must be a string, integer, or boolean.", name);
        }

        if (names.Count == 0) return null;
        var json = JsonSerializer.SerializeToUtf8Bytes(parameters);
        if (json.Length > MaxBytes)
            throw new ManagementValidationException("Channel parameters must not exceed {0} bytes.", MaxBytes);
        return Encoding.UTF8.GetString(json);
    }
}
