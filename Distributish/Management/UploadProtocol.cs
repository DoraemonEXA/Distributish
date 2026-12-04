using System.Net;
using System.Text;
using Distributish.Storage;
using tusdotnet;
using tusdotnet.FileLocks;
using tusdotnet.Models;
using tusdotnet.Models.Configuration;
using tusdotnet.Models.Expiration;
using tusdotnet.Stores;

namespace Distributish.Management;

internal static class UploadProtocol
{
    public const string CollectionPath = "/api/v1/manage/upload-content";
    private static readonly object LeaseStartedAtKey = new();

    public static void AddUploadProtocol(this IServiceCollection services)
    {
        services.AddSingleton<ReservedUploadFileIdProvider>();
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<DataRootOptions>();
            return new TusDiskStore(
                options.UploadsPath,
                deletePartialFilesOnConcat: true,
                TusDiskBufferSize.Default,
                provider.GetRequiredService<ReservedUploadFileIdProvider>());
        });
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<DataRootOptions>();
            return new DiskFileLockProvider(options.UploadsPath);
        });
        services.AddSingleton<IUploadContentStore, TusUploadContentStore>();
    }

    public static void UseUploadOffsetTracking(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (!TryGetOperationSessionId(context, out var uploadId))
            {
                await next(context);
                return;
            }

            var leases = context.RequestServices.GetRequiredService<UploadOperationLeases>();
            var timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
            var operationLease = await leases.AcquireAsync(uploadId, context.RequestAborted);
            context.Items[LeaseStartedAtKey] = timeProvider.GetUtcNow();
            try
            {
                if (HttpMethods.IsHead(context.Request.Method)
                    && await TryHandleMissingContentHeadAsync(context, uploadId, timeProvider))
                {
                    return;
                }

                if (!IsPatch(context.Request))
                {
                    await next(context);
                    return;
                }

                try
                {
                    await next(context);
                }
                finally
                {
                    var content = context.RequestServices.GetRequiredService<IUploadContentStore>();
                    var offset = await content.GetOffsetAsync(uploadId, CancellationToken.None);
                    if (offset is not null)
                    {
                        var uploads = context.RequestServices.GetRequiredService<UploadManagementService>();
                        try
                        {
                            await uploads.RecordBytesReceivedAsync(
                                uploadId,
                                offset.Value,
                                CancellationToken.None,
                                operationLeaseHeld: true);
                        }
                        catch (ManagementException)
                        {
                            // A terminal transition can win after the last bytes are persisted.
                        }
                    }
                }
            }
            finally
            {
                await operationLease.DisposeAsync();
                if (IsPatch(context.Request))
                {
                    context.RequestServices.GetRequiredService<UploadManagementService>().RequestMaintenance();
                }
            }
        });
    }

    private static bool TryGetOperationSessionId(HttpContext context, out string uploadId)
    {
        uploadId = string.Empty;
        if (HttpMethods.IsPost(context.Request.Method)
            && IsCollectionPath(context.Request.Path)
            && context.Request.Headers.TryGetValue("Upload-Metadata", out var metadata))
        {
            return ReservedUploadFileIdProvider.TryReadSessionId(metadata.ToString(), out uploadId);
        }

        if (!(IsPatch(context.Request) || HttpMethods.IsHead(context.Request.Method))
            || !context.Request.Path.StartsWithSegments(CollectionPath, out var remaining)
            || !Guid.TryParseExact(remaining.Value?.Trim('/'), "N", out var id))
        {
            return false;
        }

        uploadId = id.ToString("N");
        return true;
    }

    private static async Task<bool> TryHandleMissingContentHeadAsync(
        HttpContext context,
        string uploadId,
        TimeProvider timeProvider)
    {
        if (context.User.Identity?.IsAuthenticated != true
            || !string.Equals(
                context.Request.Headers["Tus-Resumable"].ToString(),
                "1.0.0",
                StringComparison.Ordinal))
        {
            return false;
        }

        var content = context.RequestServices.GetRequiredService<IUploadContentStore>();
        if (await content.GetOffsetAsync(uploadId, context.RequestAborted) is not null)
        {
            return false;
        }

        var uploads = context.RequestServices.GetRequiredService<UploadManagementService>();
        UploadSessionView upload;
        try
        {
            upload = await uploads.GetUploadAsync(uploadId, context.RequestAborted);
        }
        catch (ManagementNotFoundException)
        {
            return false;
        }

        context.Response.Headers["Tus-Resumable"] = "1.0.0";
        context.Response.Headers.CacheControl = "no-store";

        if (UploadStatuses.IsActive(upload.Status)
            && GetRequestEntryTime(context, timeProvider) >= upload.ExpiresAtUtc)
        {
            uploads.RequestMaintenance();
            context.Response.StatusCode = StatusCodes.Status410Gone;
            return true;
        }
        if (upload.Status is UploadStatuses.Cancelled or UploadStatuses.Expired or UploadStatuses.Failed)
        {
            context.Response.StatusCode = StatusCodes.Status410Gone;
            return true;
        }
        if (upload.Status is not (UploadStatuses.Verifying or UploadStatuses.WaitingRetry or UploadStatuses.Ready))
        {
            return false;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers["Upload-Offset"] = upload.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers["Upload-Length"] = upload.DeclaredLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (UploadStatuses.IsActive(upload.Status))
        {
            context.Response.Headers["Upload-Expires"] = upload.ExpiresAtUtc.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        }
        context.Response.Headers["Upload-Metadata"] = string.Join(',',
            EncodeMetadata("sessionId", upload.Id),
            EncodeMetadata("releaseId", upload.ReleaseId.ToString()),
            EncodeMetadata("filename", upload.FileName),
            EncodeMetadata("sha256", upload.DeclaredSha256));
        return true;
    }

    private static string EncodeMetadata(string key, string value) =>
        $"{key} {Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}";

    private static bool IsCollectionPath(PathString path) =>
        path.Equals(CollectionPath) || path.Equals(CollectionPath + "/");

    private static bool IsPatch(HttpRequest request) =>
        HttpMethods.IsPatch(request.Method)
        || (HttpMethods.IsPost(request.Method)
            && string.Equals(
                request.Headers["X-HTTP-Method-Override"].ToString(),
                HttpMethods.Patch,
                StringComparison.OrdinalIgnoreCase));

    public static void MapUploadProtocol(this WebApplication app)
    {
        app.MapTus(CollectionPath, context =>
        {
            var store = context.RequestServices.GetRequiredService<TusDiskStore>();
            var locks = context.RequestServices.GetRequiredService<DiskFileLockProvider>();
            var uploads = context.RequestServices.GetRequiredService<UploadManagementService>();
            var timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
            return Task.FromResult(new DefaultTusConfiguration
            {
                Store = store,
                FileLockProvider = locks,
                MaxAllowedUploadSizeInBytesLong = UploadManagementService.MaxInstallerBytes,
                Expiration = new SlidingExpiration(UploadManagementService.SessionLifetime),
                AllowedExtensions = new TusExtensions(
                    TusExtensions.Creation,
                    TusExtensions.Expiration),
                Events = new Events
                {
                    OnAuthorizeAsync = eventContext => AuthorizeAsync(uploads, timeProvider, eventContext),
                    OnBeforeCreateAsync = eventContext => ValidateCreateAsync(uploads, eventContext),
                    OnCreateCompleteAsync = async eventContext =>
                    {
                        var uploadId = ParseUploadId(eventContext.FileId);
                        await uploads.MarkContentCreatedAsync(
                            uploadId,
                            CancellationToken.None,
                            operationLeaseHeld: true);
                    },
                    OnBeforeWriteAsync = eventContext => ValidateWriteAsync(uploads, timeProvider, eventContext),
                    OnFileCompleteAsync = async eventContext =>
                    {
                        var uploadId = ParseUploadId(eventContext.FileId);
                        var offset = await store.GetUploadOffsetAsync(eventContext.FileId, CancellationToken.None);
                        await uploads.RecordBytesReceivedAsync(
                            eventContext.FileId,
                            offset,
                            CancellationToken.None,
                            operationLeaseHeld: true);
                        await uploads.MarkUploadCompleteAsync(
                            uploadId,
                            CancellationToken.None,
                            operationLeaseHeld: true);
                    }
                }
            });
        }).RequireAuthorization().ExcludeFromDescription();
    }

    private static async Task AuthorizeAsync(
        UploadManagementService uploads,
        TimeProvider timeProvider,
        AuthorizeContext context)
    {
        if (context.Intent is IntentType.CreateFile or IntentType.GetOptions || context.FileId is null)
        {
            return;
        }

        try
        {
            var upload = await uploads.GetUploadAsync(ParseUploadId(context.FileId), context.CancellationToken);
            if (UploadStatuses.IsActive(upload.Status)
                && GetRequestEntryTime(context.HttpContext, timeProvider) >= upload.ExpiresAtUtc)
            {
                uploads.RequestMaintenance();
                context.FailRequest(HttpStatusCode.Gone, "The upload session has expired.");
                return;
            }
            if (upload.Status is UploadStatuses.Cancelled or UploadStatuses.Expired or UploadStatuses.Failed)
            {
                context.FailRequest(HttpStatusCode.Gone, "The upload session is no longer available.");
            }
        }
        catch (ManagementNotFoundException error)
        {
            context.FailRequest(HttpStatusCode.NotFound, error.Message);
        }
        catch (ManagementValidationException error)
        {
            context.FailRequest(HttpStatusCode.BadRequest, error.Message);
        }
    }

    private static async Task ValidateCreateAsync(UploadManagementService uploads, BeforeCreateContext context)
    {
        if (context.UploadLengthIsDeferred)
        {
            context.FailRequest(HttpStatusCode.BadRequest, "Upload-Length is required.");
            return;
        }

        try
        {
            var uploadId = ParseSessionMetadata(context.Metadata);
            var releaseId = ParseMetadataGuid(context.Metadata, "releaseId");
            var fileName = ReadMetadata(context.Metadata, "filename");
            var sha256 = ReadMetadata(context.Metadata, "sha256");
            await uploads.ValidateUploadCreationAsync(
                uploadId,
                releaseId,
                fileName,
                context.UploadLength,
                sha256,
                context.CancellationToken);
        }
        catch (ManagementNotFoundException error)
        {
            context.FailRequest(HttpStatusCode.NotFound, error.Message);
        }
        catch (ManagementConflictException error)
        {
            context.FailRequest(HttpStatusCode.Conflict, error.Message);
        }
        catch (ManagementValidationException error)
        {
            context.FailRequest(HttpStatusCode.BadRequest, error.Message);
        }
    }

    private static async Task ValidateWriteAsync(
        UploadManagementService uploads,
        TimeProvider timeProvider,
        BeforeWriteContext context)
    {
        try
        {
            var upload = await uploads.GetUploadAsync(ParseUploadId(context.FileId), context.CancellationToken);
            if (upload.Direct || upload.Status != UploadStatuses.Uploading
                || GetRequestEntryTime(context.HttpContext, timeProvider) >= upload.ExpiresAtUtc)
            {
                if (UploadStatuses.IsActive(upload.Status))
                {
                    uploads.RequestMaintenance();
                }
                context.FailRequest(HttpStatusCode.Conflict, "The upload session is not writable.");
            }
        }
        catch (ManagementNotFoundException error)
        {
            context.FailRequest(HttpStatusCode.NotFound, error.Message);
        }
        catch (ManagementValidationException error)
        {
            context.FailRequest(HttpStatusCode.BadRequest, error.Message);
        }
    }

    private static Guid ParseUploadId(string fileId) =>
        Guid.TryParseExact(fileId, "N", out var uploadId)
            ? uploadId
            : throw new ManagementValidationException("Upload ID is invalid.");

    private static Guid ParseMetadataGuid(IReadOnlyDictionary<string, Metadata> metadata, string key)
    {
        var text = ReadMetadata(metadata, key);
        if (Guid.TryParse(text, out var value))
        {
            return value;
        }
        throw new ManagementValidationException("Upload metadata '{0}' is invalid.", key);
    }

    private static Guid ParseSessionMetadata(IReadOnlyDictionary<string, Metadata> metadata)
    {
        var text = ReadMetadata(metadata, "sessionId");
        if (Guid.TryParseExact(text, "N", out var value))
        {
            return value;
        }
        throw new ManagementValidationException("Upload metadata 'sessionId' is invalid.");
    }

    private static string ReadMetadata(IReadOnlyDictionary<string, Metadata> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value) || value.HasEmptyValue)
        {
            throw new ManagementValidationException("Upload metadata '{0}' is required.", key);
        }

        return value.GetString(Encoding.UTF8);
    }

    private static DateTimeOffset GetRequestEntryTime(HttpContext context, TimeProvider timeProvider) =>
        context.Items.TryGetValue(LeaseStartedAtKey, out var value) && value is DateTimeOffset startedAt
            ? startedAt
            : timeProvider.GetUtcNow();
}
