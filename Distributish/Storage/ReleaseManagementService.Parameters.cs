using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed partial class ReleaseManagementService
{
    public async Task<ChannelParametersView> GetChannelParametersAsync(
        string appId, string channelId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await FindChannel(db, appId, channelId).AsNoTracking().SingleOrDefaultAsync(cancellationToken)
            ?? throw new ManagementNotFoundException("Channel '{0}' was not found.", channelId);
        return new(channel.Revision, JsonElement.Parse(channel.ParametersJson ?? "{}"));
    }

    public async Task<ChannelParametersView> UpdateChannelParametersAsync(
        string appId, string channelId, UpdateChannelParametersRequest request,
        CancellationToken cancellationToken = default)
    {
        var json = ChannelParameters.ValidateAndSerialize(request.Parameters);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = FindChannel(db, appId, channelId);
        var updated = await channel.Where(c => c.Revision == request.ExpectedRevision)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(c => c.ParametersJson, json)
                .SetProperty(c => c.Revision, c => c.Revision + 1), cancellationToken);
        if (updated == 0)
        {
            var current = await channel.Select(c => (long?)c.Revision).SingleOrDefaultAsync(cancellationToken)
                ?? throw new ManagementNotFoundException("Channel '{0}' was not found.", channelId);
            throw new ManagementConflictException("Channel parameters changed after revision {0}.",
                [request.ExpectedRevision], currentRevision: current);
        }
        return new(request.ExpectedRevision + 1, request.Parameters);
    }

    private static IQueryable<DistributionChannel> FindChannel(DistributishDbContext db, string appId, string channelId)
    {
        appId = NormalizeIdentifier(appId, "App ID");
        channelId = NormalizeIdentifier(channelId, "Channel ID");
        return db.Channels.Where(c => c.AppId == appId && c.Id == channelId);
    }
}
