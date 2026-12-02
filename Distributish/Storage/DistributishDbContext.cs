using Microsoft.EntityFrameworkCore;

namespace Distributish.Storage;

public sealed class DistributishDbContext(DbContextOptions<DistributishDbContext> options) : DbContext(options)
{
    public DbSet<DistributionApp> Apps => Set<DistributionApp>();
    public DbSet<DistributionChannel> Channels => Set<DistributionChannel>();
    public DbSet<ReleaseDraft> Releases => Set<ReleaseDraft>();
    public DbSet<UsedTotpCode> UsedTotpCodes => Set<UsedTotpCode>();
    public DbSet<TotpCredentialState> TotpCredentialStates => Set<TotpCredentialState>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DistributionApp>(entity =>
        {
            entity.ToTable("Apps");
            entity.HasKey(app => app.Id);
            entity.Property(app => app.Id).HasMaxLength(64);
            entity.Property(app => app.DisplayName).HasMaxLength(160);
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
            entity.Property(release => release.Revision).IsConcurrencyToken();
            entity.HasIndex(release => new
            {
                release.AppId,
                release.ChannelId,
                release.Platform,
                release.Architecture,
                release.Build
            })
                .IsUnique()
                .HasFilter("\"IsDiscarded\" = 0");
            entity.HasOne(release => release.App)
                .WithMany(app => app.Releases)
                .HasForeignKey(release => release.AppId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(release => release.Channel)
                .WithMany(channel => channel.Releases)
                .HasForeignKey(release => new { release.AppId, release.ChannelId })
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
