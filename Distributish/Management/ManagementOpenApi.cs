using Microsoft.OpenApi;

namespace Distributish.Management;

internal static class ManagementOpenApi
{
    public static void AddManagementOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options =>
        {
            options.ShouldInclude = description =>
                description.RelativePath?.StartsWith("api/v1/manage/", StringComparison.Ordinal) == true;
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
                return Task.CompletedTask;
            });
        });
    }
}
