using Distributish.Storage;
using Microsoft.Net.Http.Headers;

namespace Distributish.Management;

internal static class ManagementApi
{
    private const string Prefix = "/api/v1/manage";

    public static void MapManagementApi(this WebApplication app)
    {
        var group = app.MapGroup(Prefix).RequireAuthorization().WithTags("Management");
        group.AddEndpointFilter(HandleManagementErrors);

        group.MapGet("/apps", (ReleaseManagementService releases, CancellationToken ct) =>
            releases.ListAppsAsync(ct));
        group.MapGet("/apps/{id}", (string id, ReleaseManagementService releases, CancellationToken ct) =>
            releases.GetAppAsync(id, ct));
        group.MapPost("/apps", async (CreateAppRequest request, ReleaseManagementService releases, CancellationToken ct) =>
        {
            var created = await releases.CreateAppAsync(request, ct);
            return TypedResults.Created($"{Prefix}/apps/{created.Id}", created);
        });
        group.MapPut("/apps/{id}", (string id, UpdateAppRequest request, ReleaseManagementService releases, CancellationToken ct) =>
            releases.UpdateAppAsync(id, request, ct));
        group.MapPost("/apps/{id}/channels", (string id, CreateChannelRequest request, ReleaseManagementService releases, CancellationToken ct) =>
            releases.CreateChannelAsync(id, request, ct));
        group.MapGet("/apps/{id}/logo", async (string id, ReleaseManagementService releases, CancellationToken ct) =>
        {
            var logo = await releases.GetLogoAsync(id, ct);
            return TypedResults.File(logo.Bytes, logo.ContentType, entityTag: new EntityTagHeaderValue(logo.ETag));
        }).Produces(200, typeof(byte[]), "image/png", "image/svg+xml");
        group.MapPut("/apps/{id}/logo", async (string id, long expectedRevision, HttpRequest request,
            ReleaseManagementService releases, CancellationToken ct) =>
        {
            if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
                || !string.Equals(type.MediaType.Value, "image/png", StringComparison.OrdinalIgnoreCase))
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            var updated = await releases.SetLogoAsync(id, request.Body, expectedRevision, ct);
            return Results.Ok(updated);
        }).Accepts<Stream>("image/png").Produces<AppView>();

        group.MapGet("/apps/{id}/drafts", (string id, ReleaseManagementService releases, CancellationToken ct) =>
            releases.ListDraftsAsync(id, ct));
        group.MapPost("/drafts", async (CreateDraftRequest request, ReleaseManagementService releases, CancellationToken ct) =>
        {
            var draft = await releases.CreateDraftAsync(request, ct);
            return TypedResults.Created($"{Prefix}/drafts/{draft.Id}", draft);
        }).ProducesProblem(409);
        group.MapGet("/drafts/{id:guid}", (Guid id, ReleaseManagementService releases, CancellationToken ct) =>
            releases.GetDraftAsync(id, ct));
        group.MapPut("/drafts/{id:guid}", (Guid id, UpdateDraftRequest request, ReleaseManagementService releases, CancellationToken ct) =>
            releases.UpdateDraftAsync(id, request, ct)).ProducesProblem(409);
        group.MapDelete("/drafts/{id:guid}", async (Guid id, long expectedRevision, ReleaseManagementService releases, CancellationToken ct) =>
        {
            await releases.DiscardDraftAsync(id, expectedRevision, ct);
            return TypedResults.NoContent();
        }).ProducesProblem(409);
    }

    private static async ValueTask<object?> HandleManagementErrors(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (ManagementConflictException error)
        {
            var details = new Dictionary<string, object?>();
            if (error.ExistingReleaseId is Guid id)
                details["existingReleaseId"] = id;
            if (error.CurrentRevision is long revision)
                details["currentRevision"] = revision;
            return Results.Problem(statusCode: 409, detail: error.Message, extensions: details);
        }
        catch (ManagementValidationException error)
        {
            return Results.Problem(statusCode: 400, detail: error.Message);
        }
        catch (ManagementNotFoundException error)
        {
            return Results.Problem(statusCode: 404, detail: error.Message);
        }
    }
}
