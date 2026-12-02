using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;

namespace Distributish.Localization;

internal static class SiteLanguages
{
    internal const string English = "en";
    internal const string Chinese = "zh-CN";
    internal static readonly IReadOnlyDictionary<string, string> Choices = new Dictionary<string, string>
    {
        [English] = "English",
        [Chinese] = "简体中文"
    };

    internal static void Configure(RequestLocalizationOptions options)
    {
        // The neutral Chinese culture also matches browser preferences such as zh and zh-SG.
        string[] cultures = [.. Choices.Keys, "zh"];
        options.SetDefaultCulture(English).AddSupportedCultures(cultures).AddSupportedUICultures(cultures);
        options.RequestCultureProviders = [new CookieRequestCultureProvider(), new AcceptLanguageHeaderRequestCultureProvider()];
        options.ApplyCurrentCultureToResponseHeaders = true;
    }

    internal static IResult Change(HttpContext context, [FromForm] string culture, [FromForm] string? returnUrl)
    {
        if (!Choices.ContainsKey(culture))
            return Results.BadRequest();

        context.Response.Cookies.Append(
            CookieRequestCultureProvider.DefaultCookieName,
            CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)),
            new CookieOptions
            {
                Path = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/",
                MaxAge = TimeSpan.FromDays(365),
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
                IsEssential = true
            });
        return Results.LocalRedirect(RedirectHttpResult.IsLocalUrl(returnUrl) ? returnUrl! : "/");
    }
}
