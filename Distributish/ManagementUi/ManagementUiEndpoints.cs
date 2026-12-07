using Distributish.Storage;
using Distributish.Localization;
using Distributish.Security;
using Microsoft.AspNetCore.Mvc;

namespace Distributish.ManagementUi;

public static class ManagementUiEndpoints
{
    public static IEndpointRouteBuilder MapManagementUiEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/admin/branding", async ([FromForm] string? title, [FromForm] long revision,
            [FromForm] bool? removeLogo, IFormFile? logo, SiteBrandingService branding, CancellationToken ct) =>
        {
            var result = "saved";
            try
            {
                await using var input = logo?.OpenReadStream();
                await branding.SaveAsync(title, input, removeLogo == true, revision, ct);
            }
            catch (ManagementException ex)
            {
                result = ex switch
                {
                    ManagementConflictException => "changed",
                    { MessageFormat: "Website title must contain 1-{0} characters." } => "title",
                    { MessageFormat: "Choose a new logo or remove the current logo." } => "choose",
                    _ => ManagementFeedback.GetLogoErrorCode(ex)
                };
            }
            return Results.LocalRedirect($"/admin?brandingResult={result}#site-branding");
        }).RequireAuthorization(policy => policy.AddAuthenticationSchemes(SecuritySchemes.AdminCookie).RequireAuthenticatedUser())
            .ExcludeFromDescription();
        endpoints.MapPost("/admin/storage", async (HttpRequest request, ReleaseStorageSettings storage, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            var action = form["action"].ToString();
            var fallbackOrigin = new UriBuilder(request.Scheme, request.Host.Host, request.Host.Port ?? -1)
                .Uri.GetLeftPart(UriPartial.Authority);
            var suppliedOrigin = request.Headers.Origin.FirstOrDefault();
            var origin = Uri.TryCreate(suppliedOrigin, UriKind.Absolute, out var suppliedUri)
                && suppliedUri.Scheme is "http" or "https" && suppliedUri.UserInfo.Length == 0
                && suppliedUri.AbsolutePath == "/" && suppliedUri.Query.Length == 0 && suppliedUri.Fragment.Length == 0
                    ? suppliedUri.GetLeftPart(UriPartial.Authority)
                    : fallbackOrigin;
            var feedback = action == "test" ? "testPassed" : "saved";
            var diagnostic = QueryString.Empty;
            try { await storage.SaveAsync(form, origin, ct); }
            catch (StorageSettingsException ex)
            {
                feedback = ex.Message;
                if (ex.ProviderResult != null)
                    diagnostic = QueryString.Create("storageResponse", ex.ProviderResult);
            }
            var provider = form["provider"].ToString();
            var selection = feedback != "saved" && provider is "railway" or "r2" or "custom"
                ? $"&storageProvider={provider}" : "";
            if (form["action"] == "cors" && Guid.TryParse(form["id"], out var destinationId))
            {
                if (feedback == "saved") feedback = "corsSaved";
                selection = $"&storageCors={destinationId}";
            }
            if (action == "test" && origin != fallbackOrigin)
                selection = $"&storageTestOrigin={Uri.EscapeDataString(origin)}";
            var query = new QueryString($"?storageResult={feedback}{selection}").Add(diagnostic);
            return Results.LocalRedirect($"/admin{query}#release-storage");
        }).RequireAuthorization(policy => policy.AddAuthenticationSchemes(SecuritySchemes.AdminCookie).RequireAuthenticatedUser())
            .ExcludeFromDescription();
        endpoints.MapPost("/admin/apps/{appId}/releases/{id:guid}/delete", DeleteReleaseAsync)
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes(SecuritySchemes.AdminCookie).RequireAuthenticatedUser())
            .ExcludeFromDescription();
        endpoints.MapPost(
                "/admin/apps/{appId}/logo",
                async Task<IResult> (
                    string appId,
                    IFormFile logo,
                    [FromForm] long revision,
                    ReleaseManagementService releases,
                    CancellationToken cancellationToken) =>
                {
                    try
                    {
                        await using var stream = logo.OpenReadStream();
                        await releases.SetLogoAsync(appId, stream, revision, cancellationToken);
                        return Results.LocalRedirect($"/admin/apps/{Uri.EscapeDataString(appId)}");
                    }
                    catch (ManagementException exception)
                    {
                        var error = ManagementFeedback.GetLogoErrorCode(exception);
                        return Results.LocalRedirect($"/admin/apps/{Uri.EscapeDataString(appId)}?logoError={error}");
                    }
                })
            .RequireAuthorization();

        return endpoints;
    }

    private static async Task<IResult> DeleteReleaseAsync(string appId, Guid id, [FromForm] string reviewed,
        [FromForm] string? confirmation, ReleaseManagementService releases, CancellationToken ct)
    {
        var appUrl = $"/admin/apps/{Uri.EscapeDataString(appId)}";
        try
        {
            await releases.DeleteReleaseAsync(appId, id, reviewed, confirmation, ct);
            return Results.LocalRedirect($"{appUrl}?deletion=complete#danger-zone");
        }
        catch (ManagementException error) when (error is ManagementNotFoundException or ManagementConflictException or ManagementValidationException)
        {
            var feedback = error switch
            {
                ManagementNotFoundException => "unavailable",
                ManagementConflictException => "changed",
                _ => "confirmation"
            };
            return Results.LocalRedirect($"{appUrl}?review={id}&deletion={feedback}#danger-zone");
        }
    }
}
