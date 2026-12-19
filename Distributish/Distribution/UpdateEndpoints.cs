using Distributish.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Distributish.Distribution;

internal static class UpdateEndpoints
{
    internal const string Route = "/api/v1/apps/{id}/updates";

    public static void MapUpdates(this WebApplication app)
    {
        app.MapGet(Route, DiscoverAsync).AllowAnonymous().WithTags("Distribution")
            .Produces<UpdateReply>().ProducesProblem(400).Produces(404)
            .WithDescription("Check the exact channel/platform/architecture. Installer updates take priority. Supply runtime_version alone to retrieve a full resource pack.");
        app.MapGet("/api/v1/releases/{id:guid}/manifest.json",
            (Guid id, IDbContextFactory<DistributishDbContext> factory, ReleaseManifests files, CancellationToken ct) =>
                ReadManifestAsync(id, false, factory, files, ct)).AllowAnonymous();
        app.MapGet("/api/v1/releases/{id:guid}/manifest.sig",
            (Guid id, IDbContextFactory<DistributishDbContext> factory, ReleaseManifests files, CancellationToken ct) =>
                ReadManifestAsync(id, true, factory, files, ct)).AllowAnonymous();
    }

    private static async Task<IResult> DiscoverAsync(string id, string channel, string platform, string architecture,
        long build, [FromQuery(Name = "runtime_version")] string? runtime,
        [FromQuery(Name = "resource_version")] long? resource,
        IDbContextFactory<DistributishDbContext> factory, HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "no-store";
        if (build < 0 || resource is <= 0 || runtime?.Length > 100
            || runtime != null && string.IsNullOrWhiteSpace(runtime) || resource != null && runtime == null
            || string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(platform) || string.IsNullOrWhiteSpace(architecture))
            return Results.Problem(statusCode: 400, detail: "Invalid target or installed version.");
        await using var db = await factory.CreateDbContextAsync(ct);
        var published = db.Releases.AsNoTracking().Where(r => r.AppId == id && !r.IsDiscarded && r.PublishedAtUtc != null);
        var inChannel = published.Where(r => r.ChannelId == channel);
        var settings = await inChannel.Select(r => new { r.Channel.ParametersJson }).FirstOrDefaultAsync(ct);
        if (settings == null)
            return await published.AnyAsync(ct) ? Results.Ok(new UpdateReply("no_update")) : Results.NotFound();

        JsonElement? parameters = settings.ParametersJson == null ? null : JsonElement.Parse(settings.ParametersJson);
        var target = inChannel.Where(r => r.Platform == platform
            && r.Architecture == architecture && r.ManifestKey != null);
        var selected = await target.Where(r => r.ResourceVersion == null && r.Build > build)
            .OrderByDescending(r => r.Build).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
        if (selected == null && runtime != null)
            selected = await target.Where(r => r.RuntimeVersion == runtime && r.ResourceVersion > (resource ?? 0)
                && db.CompatibleInstallers.Any(i => i.ResourceReleaseId == r.Id && i.Build == build))
                .OrderByDescending(r => r.ResourceVersion).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
        return selected is Guid releaseId
            ? Results.Ok(new UpdateReply("update", ReleaseManifests.Url(releaseId), ReleaseManifests.Url(releaseId, true), parameters))
            : Results.Ok(new UpdateReply("no_update", Parameters: parameters));
    }

    private static async Task<IResult> ReadManifestAsync(Guid id, bool signature,
        IDbContextFactory<DistributishDbContext> factory, ReleaseManifests files, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var key = await db.Releases.AsNoTracking().Where(r => r.Id == id && r.PublishedAtUtc != null && !r.IsDiscarded)
            .Select(r => r.ManifestKey).SingleOrDefaultAsync(ct);
        if (key == null) return Results.NotFound();
        try
        {
            var stream = new FileStream(files.FilePath(key.Value, signature), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return Results.File(stream, signature ? "application/octet-stream" : "application/json; charset=utf-8");
        }
        catch (FileNotFoundException) { return Results.NotFound(); }
    }

    internal sealed record UpdateReply(string Status,
        [property: JsonPropertyName("manifest_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManifestUrl = null,
        [property: JsonPropertyName("signature_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SignatureUrl = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Parameters = null);
}
