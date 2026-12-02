using System.Threading.RateLimiting;
using Distributish.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Distributish.Security;

public static class SecurityServiceCollectionExtensions
{
    public static IServiceCollection AddDistributishSecurity(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<DistributishSecurityOptions>(configuration.GetSection(DistributishSecurityOptions.SectionName));
        services.AddOptions<DistributishSecurityOptions>().PostConfigure<DataRootOptions>((options, storage) =>
            options.AdminTotpSecret ??= AdminTotpSecretFile.Read(storage));
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<TotpService>();
        services.AddSingleton<TotpCredentialStateService>();
        services.AddScoped<AdminCookieEvents>();
        services.AddAuthentication(options =>
            {
                options.DefaultScheme = SecuritySchemes.Management;
                options.DefaultChallengeScheme = SecuritySchemes.Management;
            })
            .AddPolicyScheme(SecuritySchemes.Management, SecuritySchemes.Management, options =>
            {
                options.ForwardDefaultSelector = context =>
                    context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? SecuritySchemes.CiBearer
                        : SecuritySchemes.AdminCookie;
            })
            .AddCookie(SecuritySchemes.AdminCookie, options =>
            {
                options.Cookie.Name = "Distributish.Admin";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = TimeSpan.FromHours(12);
                options.SlidingExpiration = false;
                options.LoginPath = "/admin/login";
                options.EventsType = typeof(AdminCookieEvents);
            })
            .AddScheme<AuthenticationSchemeOptions, CiBearerAuthenticationHandler>(
                SecuritySchemes.CiBearer,
                _ => { });
        services.AddOptions<CookieAuthenticationOptions>(SecuritySchemes.AdminCookie)
            .Configure<TimeProvider>((options, timeProvider) => options.TimeProvider = timeProvider);

        services.AddAuthorization();
        services.AddAntiforgery(options => options.HeaderName = "RequestVerificationToken");
        services.AddRateLimiter(options =>
        {
            options.OnRejected = static (context, _) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return ValueTask.CompletedTask;
            };
            options.AddPolicy("admin-login", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
        });

        return services;
    }
}
