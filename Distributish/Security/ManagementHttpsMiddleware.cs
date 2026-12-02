namespace Distributish.Security;

public sealed class ManagementHttpsMiddleware(
    RequestDelegate next,
    IHostEnvironment environment)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var isManagementRequest = context.Request.Path.StartsWithSegments("/admin")
            || context.Request.Path.StartsWithSegments("/api/v1/manage");
        if (!environment.IsDevelopment() && isManagementRequest && !context.Request.IsHttps)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Management access requires HTTPS.");
            return;
        }

        await next(context);
    }
}
