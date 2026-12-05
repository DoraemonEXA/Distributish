using Distributish.Storage;

namespace Distributish.Localization;

internal static class ManagementFeedback
{
    public static string Localize(UiText text, ManagementException exception)
    {
        var arguments = exception.FormatArguments.ToArray();
        if (arguments.Length > 0
            && exception.MessageFormat.StartsWith("{0} must ", StringComparison.Ordinal)
            && arguments[0] is string fieldName)
        {
            arguments[0] = text[fieldName];
        }
        return arguments.Length == 0
            ? text[exception.MessageFormat]
            : text[exception.MessageFormat, arguments];
    }

    public static string GetLogoErrorCode(ManagementException exception) => exception switch
    {
        ManagementConflictException => "app-changed",
        { MessageFormat: "Logo dimensions must be between 1 and {0} pixels." } => "dimensions",
        { MessageFormat: "Logo must be a valid PNG image: {0}" } => "invalid-png",
        { MessageFormat: "Logo must not exceed {0} bytes." } => "too-large",
        _ => "upload-failed"
    };

    public static string LocalizeLogoError(UiText text, string code, int maxDimension = LogoService.MaxLogoDimension) => code switch
    {
        "app-changed" => text["The app changed before the logo was saved."],
        "dimensions" => text["Logo dimensions must be between 1 and {0} pixels.", maxDimension],
        "invalid-png" => text["Logo must be a valid PNG image."],
        "too-large" => text["Logo must not exceed {0} bytes.", LogoService.MaxLogoBytes],
        _ => text["The logo could not be uploaded. Try another PNG file."]
    };
}
