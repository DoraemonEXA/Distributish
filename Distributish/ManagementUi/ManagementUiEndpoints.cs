using Distributish.Storage;
using Distributish.Localization;
using Microsoft.AspNetCore.Mvc;

namespace Distributish.ManagementUi;

public static class ManagementUiEndpoints
{
    public static IEndpointRouteBuilder MapManagementUiEndpoints(this IEndpointRouteBuilder endpoints)
    {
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
}
