using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using Distributish.Components;
using Distributish.Distribution;
using Distributish.Localization;
using Distributish.Management;
using Distributish.ManagementUi;
using Distributish.Security;
using Distributish.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;

try
{
    var enrollAdmin = args.FirstOrDefault() == "init-admin-totp";
    var builder = WebApplication.CreateBuilder(enrollAdmin ? args[1..] : args);
    if (enrollAdmin)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        return AdminTotpEnrollmentCommand.Run(builder.Configuration, builder.Environment, Console.Out, Console.Error);
    }

    builder.Services.AddRazorComponents();
    builder.Services.AddLocalization();
    builder.Services.AddSingleton<UiText>();
    builder.Services.Configure<RequestLocalizationOptions>(SiteLanguages.Configure);
    builder.Services.AddCascadingAuthenticationState();
    builder.Services.AddDistributishStorage(builder.Configuration, builder.Environment);
    builder.Services.AddUploadProtocol();
    builder.Services.AddDataProtection().SetApplicationName("Distributish");
    builder.Services.AddOptions<KeyManagementOptions>().Configure<DataRootOptions, ILoggerFactory>((options, storage, logs) =>
        options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(storage.KeysPath), logs));
    builder.Services.AddDistributishSecurity(builder.Configuration);
    builder.Services.AddManagementOpenApi();
    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.RespectRequiredConstructorParameters = true;
        options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    });

    var app = builder.Build();
    await app.Services.InitializeDistributishStorageAsync();
    await app.Services.InitializeDistributishSecurityAsync();
    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        app.UseHsts();
        app.UseHttpsRedirection();
    }

    app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api")
        && !context.Request.Path.StartsWithSegments("/openapi"), branch => branch.UseRequestLocalization());
    app.UseWhen(context => HttpMethods.IsGet(context.Request.Method)
        && !context.Request.Path.StartsWithSegments("/api"), branch =>
        branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));
    app.UseRouting();
    app.UseMiddleware<ManagementHttpsMiddleware>();
    app.UseRateLimiter();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseMiddleware<CookieAntiforgeryMiddleware>();
    app.UseAntiforgery();
    app.UseUploadOffsetTracking();
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/admin") || context.Request.Path.StartsWithSegments("/api/v1/manage"))
            context.Response.Headers.CacheControl = "no-store";
        await next(context);
    });

    app.MapStaticAssets();
    app.MapPost("/language", SiteLanguages.Change).AllowAnonymous().ExcludeFromDescription();
    app.MapDistributishAuthentication();
    app.MapManagementUiEndpoints();
    app.MapManagementApi();
    app.MapDistributionEndpoints();
    app.MapUpdates();
    app.MapUploadProtocol();
    if (app.Environment.IsDevelopment())
        app.MapOpenApi();
    app.MapRazorComponents<App>();
    app.Run();
    return 0;
}
catch (Exception exception) when (Assembly.GetEntryAssembly() == typeof(Program).Assembly)
{
    // Hosted callers such as WebApplicationFactory need the original exception.
    Console.Error.WriteLine(exception);
    return 1;
}

public partial class Program;
