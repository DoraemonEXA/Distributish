using Distributish.Storage;
using QRCoder;

namespace Distributish.Security;

public static class AdminTotpEnrollmentCommand
{
    public static int Run(IConfiguration configuration, IHostEnvironment environment, TextWriter output, TextWriter error)
    {
        try
        {
            var secret = configuration["Distributish:AdminTotpSecret"];
            var keySource = "Using the configured Distributish:AdminTotpSecret.";
            if (secret is null)
            {
                var storage = StorageSetup.CreateOptions(configuration, environment);
                secret = AdminTotpSecretFile.GetOrCreate(storage);
                keySource = $"Using the admin key in {AdminTotpSecretFile.GetPath(storage)}";
            }
            if (!Base32.TryDecode(secret, out var key))
            {
                error.WriteLine("The admin TOTP setting is empty or invalid. Check the configured Base32 secret before pairing.");
                return 1;
            }

            var qrCode = RenderQr(key);
            output.WriteLine(keySource);
            output.WriteLine("Scan this QR code in your authenticator to add Distributish (admin). Keep the QR code private.");
            output.Write(qrCode);
            return 0;
        }
        catch (QRCoder.Exceptions.DataTooLongException)
        {
            error.WriteLine("The configured TOTP secret is too long for an authenticator QR code.");
            return 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error.WriteLine($"Could not initialize the admin authenticator: {exception.Message}");
            return 1;
        }
    }

    private static string RenderQr(byte[] key)
    {
        var uri = $"otpauth://totp/Distributish:admin?secret={Base32.Encode(key)}&issuer=Distributish&algorithm=SHA1&digits=6&period=30";
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M);
        using var renderer = new AsciiQRCode(data);
        // Give the quiet zone a light background even on a dark terminal theme.
        const string blackOnWhite = "\e[30;47m";
        const string reset = "\e[0m";
        var rows = renderer.GetGraphicSmall(drawQuietZones: true, invert: true, endOfLine: reset + Environment.NewLine + blackOnWhite);
        return blackOnWhite + rows + reset + Environment.NewLine;
    }
}
