using System.Globalization;
using Microsoft.Extensions.Localization;

namespace Distributish.Localization;

public sealed class UiText(IStringLocalizer<UiText> localizer)
{
    public string Language => CultureInfo.CurrentUICulture.Name == "zh"
        ? SiteLanguages.Chinese
        : CultureInfo.CurrentUICulture.Name;

    public string this[string key] => localizer[key].Value;

    public string this[string key, params object?[] arguments] =>
        string.Format(CultureInfo.CurrentCulture, this[key], arguments);
}
