using Distributish.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Distributish.Security;

public sealed class TotpCredentialStateService : IDisposable
{
    private const int SingletonId = 1;
    private readonly object sync = new();
    private readonly IDbContextFactory<DistributishDbContext> dbContextFactory;
    private readonly IOptionsMonitor<DistributishSecurityOptions> options;
    private readonly IHostEnvironment environment;
    private readonly ILogger<TotpCredentialStateService> logger;
    private readonly TimeProvider timeProvider;
    private IDisposable? changeSubscription;
    private string? fingerprint;
    private Guid generation;
    private bool initialized;

    public TotpCredentialStateService(
        IDbContextFactory<DistributishDbContext> dbContextFactory,
        IOptionsMonitor<DistributishSecurityOptions> options,
        IHostEnvironment environment,
        ILogger<TotpCredentialStateService> logger,
        TimeProvider timeProvider)
    {
        this.dbContextFactory = dbContextFactory;
        this.options = options;
        this.environment = environment;
        this.logger = logger;
        this.timeProvider = timeProvider;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (sync)
        {
            Reconcile(GetFingerprint(options.CurrentValue.AdminTotpSecret));
            changeSubscription ??= options.OnChange(updated =>
            {
                try
                {
                    lock (sync)
                    {
                        Reconcile(GetFingerprint(updated.AdminTotpSecret));
                    }
                }
                catch (Exception exception)
                {
                    lock (sync)
                    {
                        initialized = false;
                    }

                    logger.LogCritical(exception, "The administrator TOTP pairing state could not be persisted.");
                }
            });
        }

        return Task.CompletedTask;
    }

    public bool AllowsSignInWithoutCode => TryGetGeneration(CredentialFingerprint.DevelopmentWithoutTotp, out _);

    public bool TryGetGeneration(string credentialFingerprint, out Guid credentialGeneration)
    {
        lock (sync)
        {
            if (initialized
                && fingerprint is not null
                && string.Equals(fingerprint, credentialFingerprint, StringComparison.Ordinal))
            {
                credentialGeneration = generation;
                return true;
            }

            credentialGeneration = default;
            return false;
        }
    }

    public bool IsCurrent(string? credentialFingerprint, string? credentialGeneration)
    {
        return Guid.TryParse(credentialGeneration, out var parsedGeneration)
            && credentialFingerprint is not null
            && TryGetGeneration(credentialFingerprint, out var currentGeneration)
            && parsedGeneration == currentGeneration;
    }

    public void Dispose()
    {
        changeSubscription?.Dispose();
        GC.SuppressFinalize(this);
    }

    private void Reconcile(string? configuredFingerprint)
    {
        using var dbContext = dbContextFactory.CreateDbContext();
        var state = dbContext.TotpCredentialStates.SingleOrDefault(state => state.Id == SingletonId);
        if (state is null)
        {
            state = new TotpCredentialState
            {
                Id = SingletonId,
                CredentialFingerprint = configuredFingerprint,
                Generation = Guid.NewGuid(),
                UpdatedAtUtc = timeProvider.GetUtcNow()
            };
            dbContext.TotpCredentialStates.Add(state);
            dbContext.SaveChanges();
        }
        else if (!string.Equals(state.CredentialFingerprint, configuredFingerprint, StringComparison.Ordinal))
        {
            state.CredentialFingerprint = configuredFingerprint;
            state.Generation = Guid.NewGuid();
            state.UpdatedAtUtc = timeProvider.GetUtcNow();
            dbContext.SaveChanges();
        }

        fingerprint = state.CredentialFingerprint;
        generation = state.Generation;
        initialized = true;
    }

    private string? GetFingerprint(string? secret)
    {
        if (environment.IsDevelopment() && string.IsNullOrWhiteSpace(secret))
            return CredentialFingerprint.DevelopmentWithoutTotp;

        return Base32.TryDecode(secret, out _) ? CredentialFingerprint.For(secret!) : null;
    }
}

public static class SecurityInitializationExtensions
{
    public static Task InitializeDistributishSecurityAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        return services.GetRequiredService<TotpCredentialStateService>()
            .InitializeAsync(cancellationToken);
    }
}
