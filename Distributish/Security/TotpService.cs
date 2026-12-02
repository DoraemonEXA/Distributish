using System.Buffers.Binary;
using System.Security.Cryptography;
using Distributish.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Distributish.Security;

public sealed class TotpService(
    IOptionsMonitor<DistributishSecurityOptions> options,
    IDbContextFactory<DistributishDbContext> dbContextFactory,
    TimeProvider timeProvider)
{
    internal const int PeriodSeconds = 30;
    private const int Digits = 6;

    public async Task<TotpValidationResult> ValidateAndConsumeAsync(string? code, CancellationToken cancellationToken)
    {
        var configuredSecret = options.CurrentValue.AdminTotpSecret;
        if (!Base32.TryDecode(configuredSecret, out var secret) || !TryNormalizeCode(code, out var normalizedCode))
        {
            return TotpValidationResult.Invalid;
        }

        var currentStep = timeProvider.GetUtcNow().ToUnixTimeSeconds() / PeriodSeconds;
        long? matchedStep = null;
        for (var offset = -1; offset <= 1; offset++)
        {
            var candidateStep = currentStep + offset;
            if (CryptographicOperations.FixedTimeEquals(
                GetCode(secret, candidateStep),
                normalizedCode))
            {
                matchedStep = candidateStep;
                break;
            }
        }

        if (matchedStep is null)
        {
            return TotpValidationResult.Invalid;
        }

        var fingerprint = CredentialFingerprint.For(configuredSecret!);
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        dbContext.UsedTotpCodes.Add(new UsedTotpCode
        {
            CredentialFingerprint = fingerprint,
            TimeStep = matchedStep.Value,
            UsedAtUtc = timeProvider.GetUtcNow()
        });

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return new TotpValidationResult(true, fingerprint);
        }
        catch (DbUpdateException)
        {
            // The unique fingerprint/time-step index makes a successful code single use,
            // including when two login requests race.
            await using var verificationContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var wasAlreadyUsed = await verificationContext.UsedTotpCodes.AnyAsync(
                usedCode => usedCode.CredentialFingerprint == fingerprint
                    && usedCode.TimeStep == matchedStep.Value,
                cancellationToken);
            if (wasAlreadyUsed)
            {
                return TotpValidationResult.Invalid;
            }

            throw;
        }
    }

    private static byte[] GetCode(byte[] secret, long timeStep)
    {
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, timeStep);
        var hash = HMACSHA1.HashData(secret, counter);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24)
            | (hash[offset + 1] << 16)
            | (hash[offset + 2] << 8)
            | hash[offset + 3];
        var code = binary % (int)Math.Pow(10, Digits);
        return System.Text.Encoding.ASCII.GetBytes(code.ToString($"D{Digits}", System.Globalization.CultureInfo.InvariantCulture));
    }

    private static bool TryNormalizeCode(string? code, out byte[] normalizedCode)
    {
        normalizedCode = [];
        if (code is null || code.Any(character =>
                character != ' ' && (character < '0' || character > '9')))
        {
            return false;
        }

        var compact = code.Replace(" ", string.Empty, StringComparison.Ordinal);
        if (compact.Length != Digits)
        {
            return false;
        }

        normalizedCode = System.Text.Encoding.ASCII.GetBytes(compact);
        return true;
    }
}

public readonly record struct TotpValidationResult(bool IsValid, string? CredentialFingerprint)
{
    public static TotpValidationResult Invalid => new(false, null);
}
