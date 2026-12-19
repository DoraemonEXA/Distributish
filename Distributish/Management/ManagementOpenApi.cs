using Distributish.Storage;
using Microsoft.OpenApi;
using System.Text.Json.Nodes;

namespace Distributish.Management;

internal static class ManagementOpenApi
{
    public static void AddManagementOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options =>
        {
            options.ShouldInclude = description =>
                description.RelativePath?.StartsWith("api/v1/manage/", StringComparison.Ordinal) == true
                || description.RelativePath == "api/v1/apps/{id}/updates";
            options.AddSchemaTransformer((schema, context, _) =>
            {
                var type = context.JsonTypeInfo.Type;
                if ((type == typeof(ChannelParametersView) || type == typeof(UpdateChannelParametersRequest)
                    || type == typeof(Distribution.UpdateEndpoints.UpdateReply)) && schema.Properties != null)
                    schema.Properties["parameters"] = ParameterSchema();
                return Task.CompletedTask;
            });
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "Distributish management API";
                document.Info.Version = "v1";
                document.Components ??= new();
                document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["CiBearer"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http, Scheme = "bearer",
                        Description = "CI publishing key over HTTPS."
                    },
                    ["AdminCookie"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = "Distributish.Admin",
                        Description = "Session established by authenticator login. For cookie writes, send the antiforgery token in the RequestVerificationToken header."
                    }
                };
                document.Security =
                [
                    new() { [new OpenApiSecuritySchemeReference("CiBearer", document)] = [] },
                    new() { [new OpenApiSecuritySchemeReference("AdminCookie", document)] = [] }
                ];
                AddTusProtocolPaths(document);
                var update = document.Paths?[Distribution.UpdateEndpoints.Route].Operations?[HttpMethod.Get];
                if (update != null)
                {
                    update.Security = [];
                    if (update.Responses?["200"].Content?.TryGetValue("application/json", out var media) == true
                        && media is OpenApiMediaType json)
                    {
                        json.Examples = new Dictionary<string, IOpenApiExample>
                        {
                            ["installer"] = UpdateExample("Build 120 discovers installer 121", "6ecf7d93-d29a-47f2-a1ec-48acfcadfa8e"),
                            ["resource"] = UpdateExample("Build 121, runtime R, resource 35 discovers resource 36", "0ca031a8-e71e-4e77-acca-d938f75db48c"),
                            ["current"] = new OpenApiExample { Value = new JsonObject
                            {
                                ["status"] = "no_update",
                                ["parameters"] = new JsonObject { [ChannelParameters.MinAppBuild] = 120 }
                            } }
                        };
                    }
                    update.Description += """

                        Example: ?channel=stable&platform=windows&architecture=x64&build=121&runtime_version=R&resource_version=35
                        HTTP 200 update: {"status":"update","manifest_url":"/api/v1/releases/{id}/manifest.json","signature_url":"/api/v1/releases/{id}/manifest.sig"}.
                        The two URLs identify the selected installer or resource release. HTTP 200 when current: {"status":"no_update"}.
                        Both statuses may include parameters shared across the requested channel. Empty parameters are omitted.
                        These public hints are outside the signed manifest. Only the client decides how to use them.
                        A resource version without a runtime returns 400. Unknown and draft-only applications return 404.
                        """;
                }
                return Task.CompletedTask;
            });
        });
    }

    private static OpenApiSchema ParameterSchema() => new()
    {
        Type = JsonSchemaType.Object,
        Description = "Up to 16 KiB of case-sensitive channel parameters. Clients may compare their installed build and resource version with the optional minimums. The server does not enforce them.",
        Properties = new Dictionary<string, IOpenApiSchema>
        {
            [ChannelParameters.MinAppBuild] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64" },
            [ChannelParameters.MinResourceVersion] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64" }
        },
        AdditionalProperties = new OpenApiSchema
        {
            Type = JsonSchemaType.String | JsonSchemaType.Integer | JsonSchemaType.Boolean
        }
    };

    private static OpenApiExample UpdateExample(string summary, string id) => new()
    {
        Summary = summary,
        Value = new JsonObject
        {
            ["status"] = "update",
            ["manifest_url"] = Storage.ReleaseManifests.Url(Guid.Parse(id)),
            ["signature_url"] = Storage.ReleaseManifests.Url(Guid.Parse(id), true),
            ["parameters"] = new JsonObject
            {
                [ChannelParameters.MinAppBuild] = 120, [ChannelParameters.MinResourceVersion] = 35,
                ["notice"] = "Save your progress before updating."
            }
        }
    };

    private static void AddTusProtocolPaths(OpenApiDocument document)
    {
        document.Paths ??= new OpenApiPaths();
        document.Paths[UploadProtocol.CollectionPath] = new OpenApiPathItem
        {
            Description = "tus 1.0 upload creation endpoint. Reserve a session with the draft upload API first.",
            Operations = new()
            {
                [HttpMethod.Post] = new OpenApiOperation
                {
                    OperationId = "CreateTusUploadContent",
                    Summary = "Create content for a reserved upload session",
                    Parameters =
                    [
                        Header("Tus-Resumable", "Must be 1.0.0."),
                        Header("Upload-Length", "Declared installer length in bytes, at most 4 GiB.", JsonSchemaType.Integer),
                        Header("Upload-Metadata", "Base64-encoded sessionId, releaseId, filename, and sha256 values.")
                    ],
                    Responses = Responses(
                        ("201", "Created. Location identifies the stable resumable upload URL."),
                        ("409", "The reservation is stale, already used, or does not match the metadata."),
                        ("413", "Upload-Length exceeds 4 GiB."))
                }
            }
        };

        document.Paths[$"{UploadProtocol.CollectionPath}/{{sessionId}}"] = new OpenApiPathItem
        {
            Description = "Stable tus resource URL returned by content creation and upload-session status.",
            Parameters =
            [
                new OpenApiParameter
                {
                    Name = "sessionId",
                    In = ParameterLocation.Path,
                    Required = true,
                    Description = "The 32-character upload session ID.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                }
            ],
            Operations = new()
            {
                [HttpMethod.Head] = new OpenApiOperation
                {
                    OperationId = "GetTusUploadOffset",
                    Summary = "Read the committed upload offset",
                    Parameters = [Header("Tus-Resumable", "Must be 1.0.0.")],
                    Responses = Responses(
                        ("200", "Returns Upload-Offset, Upload-Length, Upload-Expires, and Cache-Control: no-store."),
                        ("410", "The upload session expired or is no longer available."))
                },
                [HttpMethod.Patch] = new OpenApiOperation
                {
                    OperationId = "AppendTusUploadContent",
                    Summary = "Append bytes at the committed offset",
                    Parameters =
                    [
                        Header("Tus-Resumable", "Must be 1.0.0."),
                        Header("Upload-Offset", "Must equal the current committed offset.", JsonSchemaType.Integer)
                    ],
                    RequestBody = new OpenApiRequestBody
                    {
                        Required = true,
                        Description = "The next installer byte range.",
                        Content = new Dictionary<string, OpenApiMediaType>
                        {
                            ["application/offset+octet-stream"] = new()
                            {
                                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" }
                            }
                        }
                    },
                    Responses = Responses(
                        ("204", "Bytes persisted. Upload-Offset contains the next offset."),
                        ("409", "Upload-Offset is stale or the session is no longer writable."),
                        ("410", "The upload session expired or is no longer available."))
                }
            }
        };
    }

    private static OpenApiParameter Header(string name, string description, JsonSchemaType type = JsonSchemaType.String) => new()
    {
        Name = name,
        In = ParameterLocation.Header,
        Required = true,
        Description = description,
        Schema = new OpenApiSchema { Type = type }
    };

    private static OpenApiResponses Responses(params (string Status, string Description)[] values)
    {
        var responses = new OpenApiResponses();
        foreach (var (status, description) in values)
        {
            responses[status] = new OpenApiResponse { Description = description };
        }
        return responses;
    }
}
