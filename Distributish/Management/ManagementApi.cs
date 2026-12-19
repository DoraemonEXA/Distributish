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
        group.MapMultipartUploads();
        group.MapPost("/resource-drafts", async (ResourceDraftRequest request, ReleaseManagementService releases, CancellationToken ct) =>
        {
            var draft = await releases.CreateResourceDraftAsync(request, ct);
            return TypedResults.Created($"{Prefix}/drafts/{draft.Id}", draft);
        });
        group.MapGet("/drafts/{id:guid}/installers", (Guid id, ReleaseManagementService releases, CancellationToken ct) =>
            releases.GetInstallerOptionsAsync(id, ct));
        group.MapPut("/resource-drafts/{id:guid}", (Guid id, UpdateResourceRequest request, ReleaseManagementService releases, CancellationToken ct) =>
            releases.UpdateResourceDraftAsync(id, request, ct));
        group.MapPut("/drafts/{id:guid}/installers", (Guid id, InstallerSelection request, ReleaseManagementService releases, CancellationToken ct) =>
            releases.SetInstallersAsync(id, request, ct));
        group.MapDelete("/drafts/{id:guid}/patches/{artifactId:guid}", async (Guid id, Guid artifactId,
            long expectedRevision, ReleaseManagementService releases, CancellationToken ct) =>
        {
            await releases.RemovePatchAsync(id, artifactId, expectedRevision, ct);
            return TypedResults.NoContent();
        });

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
        const string channelParameters = "/apps/{id}/channels/{channel}/parameters";
        group.MapGet(channelParameters, (string id, string channel, ReleaseManagementService releases, CancellationToken ct) =>
            releases.GetChannelParametersAsync(id, channel, ct)).ProducesProblem(404);
        group.MapPut(channelParameters, (string id, string channel, UpdateChannelParametersRequest request,
            ReleaseManagementService releases, CancellationToken ct) =>
            releases.UpdateChannelParametersAsync(id, channel, request, ct))
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .WithDescription("Replace all parameters using the channel's expectedRevision. Send an empty parameters object to clear them. Values are public to update clients.");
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
        group.MapPost("/drafts/{id:guid}/inspect-artifact", (Guid id, InspectArtifactRequest request,
            ArtifactInspectionService inspections, CancellationToken ct) =>
            inspections.InspectCurrentArtifactAsync(id, request.ExpectedRevision, ct))
            .Produces<DraftView>().ProducesProblem(404).ProducesProblem(409);
        group.MapPost("/drafts/{id:guid}/publish", (Guid id, PublishRequest request,
            PublicationService publications, CancellationToken ct) =>
            publications.PublishAsync(id, request.ExpectedRevision, ct))
            .Produces<PublishedReleaseView>().ProducesProblem(404).ProducesProblem(409)
            .WithDescription("""
                Publish the reviewed draft revision, for example {"expectedRevision":7}.
                An app build needs an uploaded installer or an externalUrl for storefront downloads.
                Only uploaded packages are included in signed automatic updates.
                A repeated publish returns the original release and download URLs.
                A conflicting revision, active upload, missing download source, or non-increasing build returns 409.
                """);
        group.MapPut("/drafts/{id:guid}", (Guid id, UpdateDraftRequest request, ReleaseManagementService releases, CancellationToken ct) =>
            releases.UpdateDraftAsync(id, request, ct)).ProducesProblem(409);
        group.MapDelete("/drafts/{id:guid}", async (Guid id, long expectedRevision, ReleaseManagementService releases, CancellationToken ct) =>
        {
            await releases.DiscardDraftAsync(id, expectedRevision, ct);
            return TypedResults.NoContent();
        }).ProducesProblem(409);

        group.MapPost("/drafts/{id:guid}/uploads", async (
            Guid id,
            CreateUploadRequest request,
            UploadManagementService uploads,
            IUploadContentStore content,
            CancellationToken ct) =>
        {
            var upload = await uploads.CreateUploadAsync(id, request, ct);
            if (upload.Status == UploadStatuses.Uploading
                && !upload.Direct && upload.ResourceUrl is null
                && await content.GetOffsetAsync(upload.Id, ct) is not null)
            {
                await uploads.MarkContentCreatedAsync(Guid.ParseExact(upload.Id, "N"), ct);
                upload = await uploads.GetUploadAsync(upload.Id, ct);
            }
            return TypedResults.Created($"{Prefix}/uploads/{upload.Id}", ToHttpView(upload));
        }).Produces<UploadHttpView>(StatusCodes.Status201Created).ProducesProblem(409)
          .WithDescription("""
              Reserve an upload or recover the active session with the same length and SHA-256.
              For a file containing the three UTF-8 bytes of `abc`, send
              `{"build":120,"fileName":"example.bin","length":3,"sha256":"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"}`.
              If another file is already uploading, the response is HTTP 409 with the draft's currentRevision.
              """);
        group.MapGet("/uploads/{id:guid}", async (
            Guid id,
            UploadManagementService uploads,
            IUploadContentStore content,
            CancellationToken ct) =>
        {
            await uploads.ExpireUploadIfNeededAsync(id, ct);
            var upload = await uploads.GetUploadAsync(id, ct);
            if (upload.Status == UploadStatuses.Uploading
                && !upload.Direct && upload.ResourceUrl is null
                && await content.GetOffsetAsync(upload.Id, ct) is not null)
            {
                await uploads.MarkContentCreatedAsync(id, ct);
                upload = await uploads.GetUploadAsync(id, ct);
            }
            return ToHttpView(upload);
        }).WithDescription("""
            Look up the original session after an interruption or a lost final PATCH response.
            For example, a session with `status: "uploading"` and `offset: 8388608` has received 8 MiB.
            HEAD the resourceUrl before the next PATCH. When status is ready, artifact contains the verified package ID, length and SHA-256.
            """);
        group.MapDelete("/uploads/{id:guid}", async (Guid id, UploadManagementService uploads, CancellationToken ct) =>
        {
            await uploads.CancelUploadAsync(id, ct);
            return TypedResults.NoContent();
        });
        group.MapDelete("/drafts/{id:guid}/artifact", async (
            Guid id,
            long expectedRevision,
            UploadManagementService uploads,
            CancellationToken ct) =>
        {
            await uploads.RemoveCurrentArtifactAsync(id, expectedRevision, ct);
            return TypedResults.NoContent();
        }).ProducesProblem(409);
    }

    private static async ValueTask<object?> HandleManagementErrors(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (BucketCorsException error)
        {
            return Results.Problem(statusCode: 409, detail: error.Message, extensions: new Dictionary<string, object?>
            {
                ["code"] = "bucketCors", ["origin"] = error.Origin, ["method"] = error.Method,
                ["bucketHost"] = error.Authority, ["bucketStatus"] = error.Status
            });
        }
        catch (ManagementConflictException error)
        {
            var details = new Dictionary<string, object?>();
            if (error.ExistingReleaseId is Guid id)
                details["existingReleaseId"] = id;
            if (error.CurrentRevision is long revision)
                details["currentRevision"] = revision;
            if (error.HighestPublishedBuild is long build)
                details["highestPublishedBuild"] = build;
            return Results.Problem(statusCode: 409, detail: error.Message, extensions: details);
        }
        catch (DirectUploadUnavailableException)
        {
            return Results.Problem(statusCode: 503, detail: "Direct uploads failed the storage check. Retest the bucket in release storage settings.",
                extensions: new Dictionary<string, object?> { ["code"] = "directUnavailable" });
        }
        catch (Exception ex) when (context.HttpContext.Request.Path.Value?.Contains("/uploads/", StringComparison.Ordinal) == true
            && S3Bucket.IsFailure(ex, context.HttpContext.RequestAborted))
        {
            return Results.Problem(statusCode: 503, detail: "Bucket unavailable. Retry the same upload session.");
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

    private static UploadHttpView ToHttpView(UploadSessionView upload) => new(
        upload.Id,
        upload.ReleaseId,
        upload.FileName,
        upload.DeclaredLength,
        upload.DeclaredSha256,
        upload.Offset,
        upload.Status,
        upload.ExpiresAtUtc,
        upload.ErrorCode,
        upload.ErrorMessage,
        upload.Artifact,
        upload.Direct ? null : UploadProtocol.CollectionPath,
        upload.ResourceUrl,
        upload.ResourceUrl is not null,
        upload.Patch, upload.Direct, upload.Sealed);

    internal sealed record PublishRequest(long ExpectedRevision);

    internal sealed record UploadHttpView(
        string Id,
        Guid ReleaseId,
        string FileName,
        long Length,
        string Sha256,
        long Offset,
        string Status,
        DateTimeOffset ExpiresAtUtc,
        string? ErrorCode,
        string? ErrorMessage,
        ArtifactView? Artifact,
        string? UploadUrl,
        string? ResourceUrl,
        bool ContentCreated,
        PatchSource? Patch, bool Direct, bool Sealed);
}
