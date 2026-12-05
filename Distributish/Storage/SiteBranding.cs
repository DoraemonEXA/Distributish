using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed class SiteBranding
{
    public const int MaxTitleLength = 60;
    public const int MaxLogoDimension = 256;
    public int Id { get; set; } = 1;
    public string Title { get; set; } = "Distributish";
    public string? LogoStorageKey { get; set; }
    public long Revision { get; set; } = 1;
}

public sealed class SiteBrandingService(IDbContextFactory<DistributishDbContext> dbFactory, LogoService logos)
{
    public async Task<SiteBranding> ReadAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.SiteSettings.AsNoTracking().SingleAsync(ct);
    }

    public async Task SaveAsync(string? title, Stream? logo, bool removeLogo, long revision, CancellationToken ct)
    {
        title = title?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > SiteBranding.MaxTitleLength)
            throw new ManagementValidationException("Website title must contain 1-{0} characters.", SiteBranding.MaxTitleLength);
        if (removeLogo && logo != null)
            throw new ManagementValidationException("Choose a new logo or remove the current logo.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var newKey = logo == null ? null : await logos.SaveValidatedPngAsync(logo, SiteBranding.MaxLogoDimension, ct);
        try
        {
            var updated = await db.SiteSettings.Where(b => b.Id == 1 && b.Revision == revision)
                .ExecuteUpdateAsync(set => set.SetProperty(b => b.Title, title)
                    .SetProperty(b => b.LogoStorageKey, b => removeLogo ? null : newKey ?? b.LogoStorageKey)
                    .SetProperty(b => b.Revision, b => b.Revision + 1), ct);
            if (updated == 0) throw new ManagementConflictException("Website settings changed. Review them and try again.");
        }
        catch
        {
            logos.DeleteIfPresent(newKey);
            throw;
        }
    }
}
