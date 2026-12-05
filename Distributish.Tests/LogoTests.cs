using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Distributish.Storage;
using Microsoft.Data.Sqlite;

namespace Distributish.Tests;

public sealed class LogoTests : IDisposable
{
    private const string Api = "/api/v1/manage";
    private readonly string root = Directory.CreateTempSubdirectory("distributish-logo-tests-").FullName;
    private readonly string ciKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task ExactLimitsAreAcceptedAndFailedReplacementsPreserveTheLogo()
    {
        using var host = new ManagementHost(root, ciKey);
        using var client = host.CreateClient(new()
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ciKey);

        var created = await Read<AppView>(await client.PostAsJsonAsync(
            $"{Api}/apps",
            new CreateAppRequest("logo-limits", "Logo limits")));
        var generated = await client.GetAsync(created.LogoUrl);
        Assert.Equal("image/svg+xml", generated.Content.Headers.ContentType?.MediaType);
        var exactBoundary = CreatePng(LogoService.MaxLogoDimension, LogoService.MaxLogoDimension, LogoService.MaxLogoBytes);
        Assert.Equal(LogoService.MaxLogoBytes, exactBoundary.Length);

        var accepted = await Read<AppView>(await Upload(client, created, exactBoundary));
        Assert.Equal(exactBoundary, await client.GetByteArrayAsync(accepted.LogoUrl));

        var excessiveDimensions = CreatePng(LogoService.MaxLogoDimension + 1, 1, 32 * 1024);
        var dimensionFailure = await Upload(client, accepted, excessiveDimensions);
        Assert.Equal(HttpStatusCode.BadRequest, dimensionFailure.StatusCode);
        Assert.Contains("dimensions", await dimensionFailure.Content.ReadAsStringAsync());
        Assert.Equal(exactBoundary, await client.GetByteArrayAsync(accepted.LogoUrl));

        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(client, accepted, DuplicateHeader(exactBoundary))).StatusCode);
        Assert.Equal(exactBoundary, await client.GetByteArrayAsync(accepted.LogoUrl));

        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(client, accepted, CreateInflationBomb())).StatusCode);
        Assert.Equal(exactBoundary, await client.GetByteArrayAsync(accepted.LogoUrl));

        var truncated = exactBoundary[..^1];
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(client, accepted, truncated)).StatusCode);
        Assert.Equal(exactBoundary, await client.GetByteArrayAsync(accepted.LogoUrl));

        var invalid = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 1, 2, 3 };
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(client, accepted, invalid)).StatusCode);
        Assert.Equal(exactBoundary, await client.GetByteArrayAsync(accepted.LogoUrl));

        var oversized = new byte[LogoService.MaxLogoBytes + 1];
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(client, accepted, oversized)).StatusCode);
        Assert.Equal(exactBoundary, await client.GetByteArrayAsync(accepted.LogoUrl));
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, AppView app, byte[] png)
    {
        using var content = new ByteArrayContent(png);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return await client.PutAsync($"{app.LogoUrl}?expectedRevision={app.Revision}", content);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    internal static byte[] CreatePng(int width, int height, int exactLength)
    {
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        WriteBigEndian(header, 0, (uint)width);
        WriteBigEndian(header, 4, (uint)height);
        header[8] = 8;
        header[9] = 6;
        WriteChunk(png, "IHDR", header);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var scanline = new byte[checked(width * 4 + 1)];
            scanline[1] = 45;
            scanline[2] = 84;
            scanline[3] = 210;
            scanline[4] = 255;
            for (var x = 1; x < width; x++)
            {
                Buffer.BlockCopy(scanline, 1, scanline, 1 + x * 4, 4);
            }
            for (var y = 0; y < height; y++)
            {
                zlib.Write(scanline);
            }
        }
        WriteChunk(png, "IDAT", compressed.ToArray());

        const int chunkOverhead = 12;
        var paddingLength = checked(exactLength - (int)png.Length - chunkOverhead - chunkOverhead);
        Assert.True(paddingLength >= 0);
        WriteChunk(png, "vpAg", new byte[paddingLength]);
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static byte[] DuplicateHeader(byte[] png)
    {
        const int signatureLength = 8;
        const int headerChunkLength = 25;
        var result = new byte[png.Length + headerChunkLength];
        Buffer.BlockCopy(png, 0, result, 0, signatureLength + headerChunkLength);
        Buffer.BlockCopy(png, signatureLength, result, signatureLength + headerChunkLength, headerChunkLength);
        Buffer.BlockCopy(
            png,
            signatureLength + headerChunkLength,
            result,
            signatureLength + headerChunkLength * 2,
            png.Length - signatureLength - headerChunkLength);
        return result;
    }

    private static byte[] CreateInflationBomb()
    {
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        WriteBigEndian(header, 0, 1);
        WriteBigEndian(header, 4, 1);
        header[8] = 8;
        header[9] = 6;
        WriteChunk(png, "IHDR", header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(new byte[1024 * 1024]);
        }
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        WriteBigEndian(length, 0, (uint)data.Length);
        output.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        var crcInput = new byte[typeBytes.Length + data.Length];
        typeBytes.CopyTo(crcInput, 0);
        data.CopyTo(crcInput, typeBytes.Length);
        Span<byte> crc = stackalloc byte[4];
        WriteBigEndian(crc, 0, Crc32(crcInput));
        output.Write(crc);
    }

    private static void WriteBigEndian(Span<byte> bytes, int offset, uint value)
    {
        bytes[offset] = (byte)(value >> 24);
        bytes[offset + 1] = (byte)(value >> 16);
        bytes[offset + 2] = (byte)(value >> 8);
        bytes[offset + 3] = (byte)value;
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

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}
