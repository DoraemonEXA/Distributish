using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed class DistributishDbContext(DbContextOptions<DistributishDbContext> options) : DbContext(options)
{
    public DbSet<DistributionApp> Apps => Set<DistributionApp>();
    public DbSet<SiteBranding> SiteSettings => Set<SiteBranding>();
    public DbSet<DistributionChannel> Channels => Set<DistributionChannel>();
    public DbSet<ReleaseDraft> Releases => Set<ReleaseDraft>();
    public DbSet<ReleaseHistoryEntry> ReleaseHistory => Set<ReleaseHistoryEntry>();
    public DbSet<PublishedInstallerTarget> PublishedInstallerTargets => Set<PublishedInstallerTarget>();
    public DbSet<ReleaseArtifact> Artifacts => Set<ReleaseArtifact>();
    public DbSet<UploadSession> UploadSessions => Set<UploadSession>();
    public DbSet<StorageDestination> StorageDestinations => Set<StorageDestination>();
    public DbSet<CompatibleInstaller> CompatibleInstallers => Set<CompatibleInstaller>();
    public DbSet<ResourceWatermark> ResourceWatermarks => Set<ResourceWatermark>();
    public DbSet<ResourcePatch> ResourcePatches => Set<ResourcePatch>();
    public DbSet<UsedTotpCode> UsedTotpCodes => Set<UsedTotpCode>();
    public DbSet<TotpCredentialState> TotpCredentialStates => Set<TotpCredentialState>();

    internal IQueryable<ReleaseDraft> InstallerReleasesForTarget(ReleaseDraft target) =>
        Releases.AsNoTracking().Where(item => !item.IsDiscarded && item.ResourceVersion == null
            && item.AppId == target.AppId && item.ChannelId == target.ChannelId
            && item.Platform == target.Platform && item.Architecture == target.Architecture);

    internal IQueryable<PublishedInstallerTarget> PublishedTargetFor(ReleaseDraft release) =>
        PublishedInstallerTargets.Where(target => target.AppId == release.AppId
            && target.ChannelId == release.ChannelId && target.Platform == release.Platform
            && target.Architecture == release.Architecture);

    internal Task<long?> HighestPublishedInstallerBuildAsync(ReleaseDraft release, CancellationToken cancellationToken) =>
        PublishedTargetFor(release).Select(target => (long?)target.HighestBuild).SingleOrDefaultAsync(cancellationToken);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SiteBranding>(entity =>
        {
            entity.Property(brand => brand.Title).HasMaxLength(SiteBranding.MaxTitleLength);
            entity.HasData(new SiteBranding());
        });
        modelBuilder.Entity<StorageDestination>().HasIndex(item => item.Active)
            .IsUnique().HasFilter("\"Active\" = 1");
        modelBuilder.Entity<ReleaseArtifact>().HasOne<StorageDestination>().WithMany()
            .HasForeignKey(item => item.DestinationId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<UploadSession>().HasOne<StorageDestination>().WithMany()
            .HasForeignKey(item => item.DestinationId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<ReleaseHistoryEntry>(entity =>
        {
            entity.HasKey(entry => entry.ReleaseId);
            entity.Property(entry => entry.Status).HasConversion<string>();
            entity.HasIndex(entry => new { entry.AppId, entry.ExpiresUtcTicks });
            entity.HasIndex(entry => entry.ExpiresUtcTicks);
        });

        modelBuilder.Entity<DistributionApp>(entity =>
        {
            entity.ToTable("Apps");
            entity.HasKey(app => app.Id);
            entity.Property(app => app.Id).HasMaxLength(64);
            entity.Property(app => app.DisplayName).HasMaxLength(160);
            entity.Property(app => app.Description).HasMaxLength(ProjectDetails.MaxDescriptionLength);
            entity.Property(app => app.IsPublicInStore).HasDefaultValue(false);
            entity.Property(app => app.LogoStorageKey).HasMaxLength(100);
            entity.Property(app => app.Revision).IsConcurrencyToken();
        });

        modelBuilder.Entity<DistributionChannel>(entity =>
        {
            entity.ToTable("Channels");
            entity.HasKey(channel => new { channel.AppId, channel.Id });
            entity.Property(channel => channel.AppId).HasMaxLength(64);
            entity.Property(channel => channel.Id).HasMaxLength(64);
            entity.HasOne(channel => channel.App)
                .WithMany(app => app.Channels)
                .HasForeignKey(channel => channel.AppId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReleaseDraft>(entity =>
        {
            entity.ToTable("Releases");
            entity.HasKey(release => release.Id);
            entity.Property(release => release.AppId).HasMaxLength(64);
            entity.Property(release => release.ChannelId).HasMaxLength(64);
            entity.Property(release => release.Platform).HasMaxLength(64);
            entity.Property(release => release.Architecture).HasMaxLength(64);
            entity.Property(release => release.DisplayVersion).HasMaxLength(100);
            entity.Property(release => release.ReleaseNotes).HasMaxLength(32_000);
            entity.Property(release => release.ExternalUrl).HasMaxLength(ProjectDetails.MaxUrlLength);
            entity.Property(release => release.Revision).IsConcurrencyToken();
            entity.Property(release => release.ActiveUploadSessionId).HasMaxLength(64);
            entity.HasIndex(release => new { release.AppId, release.ChannelId, release.PublicationOrder })
                .IsUnique()
                .HasFilter("\"PublicationOrder\" IS NOT NULL AND NOT \"IsDiscarded\"");
            entity.HasIndex(release => new { release.IsDiscarded, release.Id })
                .HasFilter("\"PublishedAtUtc\" IS NOT NULL AND \"IsDiscarded\"");
            entity.HasIndex(release => new
            {
                release.AppId,
                release.ChannelId,
                release.Platform,
                release.Architecture,
                release.Build
            })
                .IsUnique()
                .HasFilter("\"IsDiscarded\" = 0 AND \"ResourceVersion\" IS NULL");
            entity.HasOne(release => release.App)
                .WithMany(app => app.Releases)
                .HasForeignKey(release => release.AppId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(release => release.Channel)
                .WithMany(channel => channel.Releases)
                .HasForeignKey(release => new { release.AppId, release.ChannelId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CompatibleInstaller>(entity =>
        {
            // The installer snapshot outlives retention of the installer itself.
            entity.HasKey(item => new { item.ResourceReleaseId, item.InstallerReleaseId });
            entity.HasOne<ReleaseDraft>().WithMany().HasForeignKey(item => item.ResourceReleaseId);
        });
        modelBuilder.Entity<ResourceWatermark>().HasKey(item => new { item.InstallerReleaseId, item.RuntimeVersion });
        modelBuilder.Entity<ResourcePatch>(entity =>
        {
            entity.HasKey(item => new { item.ReleaseId, item.SourceVersion, item.SourceSha256, item.Format });
            entity.HasIndex(item => item.ArtifactId).IsUnique();
            entity.HasOne<ReleaseDraft>().WithMany().HasForeignKey(item => item.ReleaseId);
        });
        modelBuilder.Entity<PublishedInstallerTarget>(entity =>
        {
            entity.HasKey(target => new { target.AppId, target.ChannelId, target.Platform, target.Architecture });
            entity.Property(target => target.Platform).HasMaxLength(64);
            entity.Property(target => target.Architecture).HasMaxLength(64);
            entity.HasOne<DistributionChannel>().WithMany()
                .HasForeignKey(target => new { target.AppId, target.ChannelId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReleaseArtifact>(entity =>
        {
            entity.ToTable("Artifacts");
            entity.HasKey(artifact => artifact.Id);
            entity.Property(artifact => artifact.SourceUploadSessionId).HasMaxLength(64);
            entity.Property(artifact => artifact.StorageKey).HasMaxLength(100);
            entity.Property(artifact => artifact.FileName).HasMaxLength(255);
            entity.Property(artifact => artifact.Sha256).HasMaxLength(64);
            entity.Property(artifact => artifact.InspectionJson).HasMaxLength(16_000);
            entity.HasIndex(artifact => artifact.SourceUploadSessionId).IsUnique();
            entity.HasIndex(artifact => artifact.StorageKey).IsUnique();
            entity.HasOne<ReleaseDraft>()
                .WithMany()
                .HasForeignKey(artifact => artifact.ReleaseId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<UploadSession>(entity =>
        {
            entity.ToTable("UploadSessions");
            entity.HasKey(upload => upload.Id);
            entity.Property(upload => upload.Id).HasMaxLength(64);
            entity.Property(upload => upload.FileName).HasMaxLength(255);
            entity.Property(upload => upload.DeclaredSha256).HasMaxLength(64);
            entity.Property(upload => upload.Status).HasMaxLength(32);
            entity.Property(upload => upload.FinalStorageKey).HasMaxLength(100);
            entity.Property(upload => upload.ReleaseDisplayVersion).HasMaxLength(100);
            entity.Property(upload => upload.ErrorCode).HasMaxLength(64);
            entity.Property(upload => upload.ErrorMessage).HasMaxLength(1000);
            entity.HasIndex(upload => upload.ArtifactId).IsUnique();
            entity.HasIndex(upload => new { upload.ReleaseId, upload.CreatedOrder }).IsUnique();
            entity.HasOne<ReleaseDraft>()
                .WithMany()
                .HasForeignKey(upload => upload.ReleaseId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<UsedTotpCode>(entity =>
        {
            entity.ToTable("UsedTotpCodes");
            entity.HasKey(code => code.Id);
            entity.Property(code => code.CredentialFingerprint).HasMaxLength(128);
            entity.HasIndex(code => new { code.CredentialFingerprint, code.TimeStep }).IsUnique();
        });

        modelBuilder.Entity<TotpCredentialState>(entity =>
        {
            entity.ToTable("TotpCredentialState", table =>
                table.HasCheckConstraint("CK_TotpCredentialState_Singleton", "\"Id\" = 1"));
            entity.HasKey(state => state.Id);
            entity.Property(state => state.Id).ValueGeneratedNever();
            entity.Property(state => state.CredentialFingerprint).HasMaxLength(128);
        });
    }
}
