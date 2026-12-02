using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
namespace Distributish.Security;

public sealed class AdminCookieEvents(TotpCredentialStateService credentialState) : CookieAuthenticationEvents
{
    public override Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var ticketFingerprint = context.Principal?.FindFirst(SecuritySchemes.CredentialFingerprintClaim)?.Value;
        var ticketGeneration = context.Principal?.FindFirst(SecuritySchemes.CredentialGenerationClaim)?.Value;
        if (!credentialState.IsCurrent(ticketFingerprint, ticketGeneration))
        {
            context.RejectPrincipal();
        }

        return Task.CompletedTask;
    }

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    }

    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
