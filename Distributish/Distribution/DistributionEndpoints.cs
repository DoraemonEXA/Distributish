using Distributish.Storage;
using Microsoft.Net.Http.Headers;

namespace Distributish.Distribution;

internal static class DistributionEndpoints
{
    public static void MapDistributionEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1").AllowAnonymous();
        group.MapGet("/site/logo", async (SiteBrandingService branding, LogoService logos, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            var settings = await branding.ReadAsync(ct);
            if (settings.LogoStorageKey == null) return Results.NotFound();
            var logo = await logos.GetAsync("site", settings.LogoStorageKey, ct);
            return Results.File(logo.Bytes, logo.ContentType, entityTag: new EntityTagHeaderValue(logo.ETag));
        });
        group.MapGet("/apps/{id}/logo", async (string id, HttpContext context, StorefrontService store, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-cache";
            var logo = await store.GetLogoAsync(id, context.User.Identity?.IsAuthenticated == true, ct);
            return logo is null ? Results.NotFound()
                : Results.File(logo.Bytes, logo.ContentType, entityTag: new EntityTagHeaderValue(logo.ETag));
        });

        group.MapMethods("/artifacts/{id:guid}/download", [HttpMethods.Get, HttpMethods.Head],
            async (Guid id, StorefrontService store, CancellationToken ct) =>
            {
                var file = await store.GetDownloadAsync(id, ct);
                return file ?? Results.NotFound();
            });
    }
}
