using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Antiforgery;

namespace Distributish.Security;

public static class AuthenticationEndpoints
{
    public static IEndpointRouteBuilder MapDistributishAuthentication(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/admin/session", LoginAsync)
            .AllowAnonymous()
            .RequireRateLimiting("admin-login");

        endpoints.MapPost("/admin/logout", (Func<HttpContext, Task<IResult>>)LogoutAsync)
            .RequireAuthorization()
            .WithMetadata(new RequireAntiforgeryTokenAttribute());

        return endpoints;
    }

    private static async Task<IResult> LoginAsync(
        HttpContext context,
        TotpService totpService,
        TotpCredentialStateService credentialState,
        IAntiforgery antiforgery,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasFormContentType)
        {
            return Results.BadRequest();
        }

        try
        {
            await antiforgery.ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            return Results.BadRequest();
        }

        var form = await context.Request.ReadFormAsync(cancellationToken);
        var fingerprint = CredentialFingerprint.DevelopmentWithoutTotp;
        if (!credentialState.TryGetGeneration(fingerprint, out var credentialGeneration))
        {
            var validation = await totpService.ValidateAndConsumeAsync(form["code"], cancellationToken);
            if (!validation.IsValid || !credentialState.TryGetGeneration(validation.CredentialFingerprint!, out credentialGeneration))
            {
                return Results.Redirect("/admin/login?error=invalid");
            }

            fingerprint = validation.CredentialFingerprint!;
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.Name, "admin"),
            new Claim(ClaimTypes.Role, "publisher"),
            new Claim(SecuritySchemes.CredentialFingerprintClaim, fingerprint),
            new Claim(SecuritySchemes.CredentialGenerationClaim, credentialGeneration.ToString("D"))
        };
        var identity = new ClaimsIdentity(claims, SecuritySchemes.AdminCookie);
        var properties = new AuthenticationProperties
        {
            AllowRefresh = false,
            IsPersistent = true,
            ExpiresUtc = timeProvider.GetUtcNow().AddHours(12)
        };
        await context.SignInAsync(
            SecuritySchemes.AdminCookie,
            new ClaimsPrincipal(identity),
            properties);

        return Results.LocalRedirect(GetLocalReturnUrl(form["returnUrl"]));
    }

    private static async Task<IResult> LogoutAsync(HttpContext context)
    {
        await context.SignOutAsync(SecuritySchemes.AdminCookie);
        return Results.Redirect("/admin/login");
    }

    private static string GetLocalReturnUrl(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && value.StartsWith("/", StringComparison.Ordinal)
            && !value.StartsWith("//", StringComparison.Ordinal)
            && !value.Contains('\\')
            && !value.Any(char.IsControl)
            && Uri.TryCreate(value, UriKind.Relative, out _)
                ? value
                : "/admin";
    }
}
