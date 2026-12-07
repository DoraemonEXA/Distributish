namespace Distributish.Storage;

public static class ProjectDetails
{
    public const int MaxDescriptionLength = 2000;
    public const int MaxLinks = 5;
    public const int MaxUrlLength = 2048;

    internal static string? ValidateDescription(string? description)
    {
        description = description?.Trim();
        if (description?.Length > MaxDescriptionLength)
            throw new ManagementValidationException("Description must not exceed {0} characters.", MaxDescriptionLength);
        return string.IsNullOrEmpty(description) ? null : description;
    }

    public static string[] SplitLinks(string? links) =>
        links?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];

    internal static string? ValidateLinks(string[]? links)
    {
        if (links is null or { Length: 0 }) return null;
        if (links.Length > MaxLinks)
            throw new ManagementValidationException("Enter up to {0} project links.", MaxLinks);
        return string.Join('\n', links.Select(link => ValidateUrl(link)
            ?? throw new ManagementValidationException("Enter an absolute HTTP or HTTPS link.")));
    }

    internal static string? ValidateUrl(string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (!IsValidUrl(value))
            throw new ManagementValidationException("Enter an absolute HTTP or HTTPS link.");
        return value;
    }

    internal static bool IsValidUrl(string value) =>
        value.Length <= MaxUrlLength && !value.Contains('\\') &&
        !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString();
}
