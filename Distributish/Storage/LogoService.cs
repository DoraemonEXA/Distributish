using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using StbImageSharp;

namespace Distributish.Storage;

public sealed class LogoService(DataRootOptions options)
{
    public const int MaxLogoBytes = 2 * 1024 * 1024;
    public const int MaxLogoDimension = 2048;

    public Task<string> SaveValidatedPngAsync(Stream input, CancellationToken cancellationToken = default) =>
        SaveValidatedPngAsync(input, MaxLogoDimension, cancellationToken);

    internal async Task<string> SaveValidatedPngAsync(Stream input, int maxDimension, CancellationToken cancellationToken)
    {
        await using var buffer = new MemoryStream();
        await CopyBoundedAsync(input, buffer, MaxLogoBytes, cancellationToken);
        buffer.Position = 0;

        int width;
        int height;
        try
        {
            var png = ValidatePngContainer(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
            width = png.Width;
            height = png.Height;
            if (width < 1 || width > maxDimension || height < 1 || height > maxDimension)
            {
                throw new ManagementValidationException(
                    "Logo dimensions must be between 1 and {0} pixels.",
                    maxDimension);
            }

            _ = checked(width * height * 4);
            ValidateInflatedSize(png.CompressedImageData, width, height);
            buffer.Position = 0;
            _ = ImageResult.FromStream(buffer, ColorComponents.RedGreenBlueAlpha);
        }
        catch (ManagementValidationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ManagementValidationException("Logo must be a valid PNG image: {0}", exception.Message);
        }

        var storageKey = $"{Guid.NewGuid():N}.png";
        var finalPath = Path.Combine(options.LogosPath, storageKey);
        var temporaryPath = Path.Combine(options.LogosPath, $".{storageKey}.tmp");
        try
        {
            buffer.Position = 0;
            await using (var output = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await buffer.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, finalPath);
            return storageKey;
        }
        catch
        {
            TryDelete(temporaryPath);
            throw;
        }
    }

    public Task<LogoContent> GetAsync(string appId, string? storageKey, CancellationToken cancellationToken = default)
    {
        return storageKey is null
            ? Task.FromResult(CreateIdenticon(appId))
            : ReadUploadedAsync(storageKey, cancellationToken);
    }

    public void DeleteIfPresent(string? storageKey)
    {
        if (storageKey is not null)
        {
            TryDelete(Path.Combine(options.LogosPath, Path.GetFileName(storageKey)));
        }
    }

    private async Task<LogoContent> ReadUploadedAsync(string storageKey, CancellationToken cancellationToken)
    {
        var safeKey = Path.GetFileName(storageKey);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(options.LogosPath, safeKey), cancellationToken);
        return new LogoContent(bytes, "image/png", CreateETag(bytes));
    }

    private static LogoContent CreateIdenticon(string appId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(appId));
        const int cells = 5;
        var hue = hash[15] * 360 / 256;
        var svg = new StringBuilder(640);
        svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 5 5\" shape-rendering=\"crispEdges\">")
            .Append("<rect width=\"5\" height=\"5\" fill=\"#f6f7fb\"/>")
            .Append("<g fill=\"hsl(").Append(hue).Append(" 68% 48%)\">");
        for (var y = 0; y < cells; y++)
        {
            for (var x = 0; x < cells; x++)
            {
                var mirroredX = Math.Min(x, cells - 1 - x);
                if ((hash[(y * 3 + mirroredX) % 15] & 1) == 1)
                {
                    svg.Append("<rect x=\"").Append(x).Append("\" y=\"").Append(y)
                        .Append("\" width=\"1\" height=\"1\"/>");
                }
            }
        }
        svg.Append("</g></svg>");
        var bytes = Encoding.UTF8.GetBytes(svg.ToString());
        return new LogoContent(bytes, "image/svg+xml", CreateETag(bytes));
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ (0xedb88320u & (uint)-(int)(crc & 1));
            }
        }
        return ~crc;
    }

    private static async Task CopyBoundedAsync(
        Stream input,
        Stream output,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var rented = new byte[64 * 1024];
        var total = 0;
        int read;
        while ((read = await input.ReadAsync(rented, cancellationToken)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new ManagementValidationException("Logo must not exceed {0} bytes.", maxBytes);
            }
            await output.WriteAsync(rented.AsMemory(0, read), cancellationToken);
        }
    }

    private static (int Width, int Height, byte[] CompressedImageData) ValidatePngContainer(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length < signature.Length || !bytes[..signature.Length].SequenceEqual(signature))
        {
            throw new InvalidDataException("PNG signature is missing.");
        }

        var offset = signature.Length;
        var sawHeader = false;
        var sawImageData = false;
        var sawEnd = false;
        var width = 0;
        var height = 0;
        using var imageData = new MemoryStream();
        while (offset < bytes.Length)
        {
            if (bytes.Length - offset < 12)
            {
                throw new InvalidDataException("PNG chunk is truncated.");
            }
            var rawLength = ReadBigEndian(bytes, offset);
            if (rawLength > int.MaxValue)
            {
                throw new InvalidDataException("PNG chunk is too large.");
            }
            var length = (int)rawLength;
            offset += 4;
            if (bytes.Length - offset < 8 || length > bytes.Length - offset - 8)
            {
                throw new InvalidDataException("PNG chunk is truncated.");
            }

            var typeAndData = bytes.Slice(offset, 4 + length);
            var type = Encoding.ASCII.GetString(typeAndData[..4]);
            var expectedCrc = ReadBigEndian(bytes, offset + 4 + length);
            if (Crc32(typeAndData) != expectedCrc)
            {
                throw new InvalidDataException("PNG chunk checksum is invalid.");
            }

            if (type == "IHDR")
            {
                if (sawHeader || offset != signature.Length + 4 || length != 13)
                {
                    throw new InvalidDataException("PNG header is invalid.");
                }
                width = checked((int)ReadBigEndian(typeAndData, 4));
                height = checked((int)ReadBigEndian(typeAndData, 8));
                sawHeader = true;
            }
            else if (!sawHeader)
            {
                throw new InvalidDataException("PNG header is missing.");
            }
            else if (type == "IDAT")
            {
                sawImageData = true;
                imageData.Write(typeAndData[4..]);
            }
            if (type == "IEND")
            {
                if (length != 0)
                {
                    throw new InvalidDataException("PNG end chunk is invalid.");
                }
                sawEnd = true;
                offset += 4 + length + 4;
                break;
            }
            offset += 4 + length + 4;
        }

        if (!sawHeader || !sawImageData || !sawEnd || offset != bytes.Length)
        {
            throw new InvalidDataException("PNG is incomplete or contains bytes after its end chunk.");
        }
        return (width, height, imageData.ToArray());
    }

    private static void ValidateInflatedSize(byte[] compressedImageData, int width, int height)
    {
        // Eight bytes per pixel covers the widest legal PNG format (16-bit RGBA).
        // Extra scanline allowance covers filter bytes and all seven Adam7 passes.
        var maximumInflatedBytes = checked((long)width * height * 8 + (long)height * 7 + 1024);
        using var compressed = new MemoryStream(compressedImageData, writable: false);
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        Span<byte> scratch = stackalloc byte[16 * 1024];
        long inflatedBytes = 0;
        int read;
        while ((read = zlib.Read(scratch)) > 0)
        {
            inflatedBytes += read;
            if (inflatedBytes > maximumInflatedBytes)
            {
                throw new InvalidDataException("PNG image data expands beyond its declared dimensions.");
            }
        }
    }

    private static uint ReadBigEndian(ReadOnlySpan<byte> bytes, int offset) =>
        ((uint)bytes[offset] << 24)
        | ((uint)bytes[offset + 1] << 16)
        | ((uint)bytes[offset + 2] << 8)
        | bytes[offset + 3];

    private static string CreateETag(byte[] bytes) => $"\"{Convert.ToHexString(SHA256.HashData(bytes))}\"";

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
