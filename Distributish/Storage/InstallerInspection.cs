using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;

[assembly: InternalsVisibleTo("Distributish.Tests")]

namespace Distributish.Storage;

internal enum InstallerInspectionStatus
{
    Detected,
    Unsupported,
    Invalid,
    Failed
}

internal enum InstallerInspectionConfidence
{
    High,
    Advisory
}

internal sealed record InstallerInspection(
    InstallerInspectionStatus Status,
    string Format,
    InstallerInspectionConfidence Confidence,
    string? SuggestedPlatform,
    string? SuggestedArchitecture,
    long? SuggestedBuild,
    string? SuggestedDisplayVersion,
    string? PackageId,
    string[] SupportedAbis,
    bool IsSplit,
    string[] Warnings);

internal interface IInstallerInspectionReader
{
    long Length { get; }
    ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken);
}

internal static class InstallerInspector
{
    internal static ValueTask<InstallerInspection> InspectAsync(
        string fileName,
        IInstallerInspectionReader reader,
        CancellationToken cancellationToken = default)
    {
        var extension = Path.GetExtension(fileName);
        if (extension.Equals(".apk", StringComparison.OrdinalIgnoreCase))
            return ApkInstallerInspector.InspectAsync(reader, cancellationToken);
        if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return PeInstallerInspector.InspectAsync(reader, cancellationToken);
        return ValueTask.FromResult(Unsupported(extension));
    }

    private static InstallerInspection Unsupported(string extension) => new(
        InstallerInspectionStatus.Unsupported,
        extension.TrimStart('.').ToLowerInvariant(),
        InstallerInspectionConfidence.Advisory,
        null, null, null, null, null, [], false, ["unsupported_format"]);
}

internal static class InspectionReaderExtensions
{
    internal static async ValueTask ReadExactlyAsync(
        this IInstallerInspectionReader reader,
        long offset,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        if (offset < 0 || buffer.Length > reader.Length || offset > reader.Length - buffer.Length)
            throw new InspectionFormatException("range_outside_file");

        var read = 0;
        while (read < buffer.Length)
        {
            var count = await reader.ReadAsync(offset + read, buffer[read..], cancellationToken);
            if (count <= 0 || count > buffer.Length - read)
                throw new InspectionFormatException("unexpected_end_of_file");
            read += count;
        }
    }
}

internal sealed class InspectionFormatException(string warning) : Exception(warning)
{
    internal string Warning { get; } = warning;
}

internal static class ApkInstallerInspector
{
    private const uint EndOfCentralDirectorySignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint Zip64EndOfCentralDirectorySignature = 0x06064b50;
    private const uint CentralDirectorySignature = 0x02014b50;
    private const uint LocalHeaderSignature = 0x04034b50;
    private const int MaximumTailLength = 65_557;
    private const int MaximumCentralDirectoryLength = 16 * 1024 * 1024;
    private const int MaximumEntries = 100_000;
    private const int MaximumManifestLength = 4 * 1024 * 1024;
    private static readonly HashSet<string> KnownAbis = new(StringComparer.Ordinal)
    {
        "armeabi-v7a", "arm64-v8a", "x86", "x86_64"
    };

    internal static async ValueTask<InstallerInspection> InspectAsync(
        IInstallerInspectionReader reader,
        CancellationToken cancellationToken)
    {
        try
        {
            var archive = await ReadArchiveAsync(reader, cancellationToken);
            var manifestBytes = await ReadEntryAsync(reader, archive.Manifest, cancellationToken);
            var manifest = AndroidBinaryManifest.Read(manifestBytes);
            var warnings = new List<string>(manifest.Warnings);
            var build = CombineVersionCode(manifest.VersionCode, manifest.VersionCodeMajor, warnings);

            if (manifest.IsSplit)
            {
                warnings.Add("split_apk_unsupported");
                return new InstallerInspection(
                    InstallerInspectionStatus.Detected, "apk", InstallerInspectionConfidence.High,
                    null, null, null, null, manifest.PackageId, archive.Abis, true, [.. warnings]);
            }

            if (archive.Abis.Length == 1)
                warnings.Add("single_native_abi");
            if (build is null)
                warnings.Add("version_code_unavailable");

            return new InstallerInspection(
                InstallerInspectionStatus.Detected, "apk", InstallerInspectionConfidence.High,
                "android", "universal", build, manifest.VersionName, manifest.PackageId,
                archive.Abis, false, [.. warnings]);
        }
        catch (InspectionFormatException exception)
        {
            return Invalid(exception.Warning);
        }
        catch (InvalidDataException)
        {
            return Invalid("invalid_compressed_manifest");
        }
        catch (OverflowException)
        {
            return Invalid("invalid_archive_bounds");
        }
    }

    private static InstallerInspection Invalid(string warning) => new(
        InstallerInspectionStatus.Invalid, "apk", InstallerInspectionConfidence.High,
        null, null, null, null, null, [], false, [warning]);

    private static long? CombineVersionCode(uint? code, uint? major, List<string> warnings)
    {
        if (code is null)
            return null;
        var combined = ((ulong)(major ?? 0) << 32) | code.Value;
        if (combined <= long.MaxValue)
            return (long)combined;
        warnings.Add("version_code_out_of_range");
        return null;
    }

    private static async ValueTask<ApkArchive> ReadArchiveAsync(
        IInstallerInspectionReader reader,
        CancellationToken cancellationToken)
    {
        if (reader.Length < 22)
            throw new InspectionFormatException("invalid_zip");

        var tailLength = (int)Math.Min(reader.Length, MaximumTailLength);
        var tail = new byte[tailLength];
        var tailOffset = reader.Length - tailLength;
        await reader.ReadExactlyAsync(tailOffset, tail, cancellationToken);
        var eocdIndex = FindSignatureBackwards(tail, EndOfCentralDirectorySignature);
        if (eocdIndex < 0 || eocdIndex + 22 > tail.Length)
            throw new InspectionFormatException("invalid_zip");

        var eocd = tail.AsSpan(eocdIndex);
        var commentLength = U16(eocd, 20);
        if (eocdIndex + 22 + commentLength != tail.Length)
            throw new InspectionFormatException("invalid_zip_comment");
        if (U16(eocd, 4) != 0 || U16(eocd, 6) != 0)
            throw new InspectionFormatException("multi_disk_zip_unsupported");

        ulong entryCount = U16(eocd, 10);
        ulong directoryLength = U32(eocd, 12);
        ulong directoryOffset = U32(eocd, 16);
        if (entryCount == ushort.MaxValue || directoryLength == uint.MaxValue || directoryOffset == uint.MaxValue)
        {
            var eocdAbsolute = checked(tailOffset + eocdIndex);
            if (eocdAbsolute < 20)
                throw new InspectionFormatException("invalid_zip64");
            var locator = new byte[20];
            await reader.ReadExactlyAsync(eocdAbsolute - 20, locator, cancellationToken);
            if (U32(locator, 0) != Zip64LocatorSignature || U32(locator, 4) != 0 || U32(locator, 16) != 1)
                throw new InspectionFormatException("invalid_zip64");
            var zip64Offset = ToLong(U64(locator, 8));
            var zip64 = new byte[56];
            await reader.ReadExactlyAsync(zip64Offset, zip64, cancellationToken);
            if (U32(zip64, 0) != Zip64EndOfCentralDirectorySignature
                || U32(zip64, 16) != 0 || U32(zip64, 20) != 0)
                throw new InspectionFormatException("invalid_zip64");
            entryCount = U64(zip64, 32);
            directoryLength = U64(zip64, 40);
            directoryOffset = U64(zip64, 48);
        }

        if (entryCount > MaximumEntries || directoryLength > MaximumCentralDirectoryLength)
            throw new InspectionFormatException("zip_directory_budget_exceeded");
        var directoryOffsetLong = ToLong(directoryOffset);
        var directoryLengthInt = checked((int)directoryLength);
        if (directoryOffsetLong > reader.Length - directoryLengthInt)
            throw new InspectionFormatException("invalid_zip_directory");

        var directory = new byte[directoryLengthInt];
        await reader.ReadExactlyAsync(directoryOffsetLong, directory, cancellationToken);
        ZipEntry? manifest = null;
        var abis = new HashSet<string>(StringComparer.Ordinal);
        var cursor = 0;
        for (ulong index = 0; index < entryCount; index++)
        {
            if (cursor > directory.Length - 46 || U32(directory, cursor) != CentralDirectorySignature)
                throw new InspectionFormatException("invalid_zip_directory");
            var nameLength = U16(directory, cursor + 28);
            var extraLength = U16(directory, cursor + 30);
            var entryCommentLength = U16(directory, cursor + 32);
            var recordLength = checked(46 + nameLength + extraLength + entryCommentLength);
            if (cursor > directory.Length - recordLength)
                throw new InspectionFormatException("invalid_zip_directory");

            var flags = U16(directory, cursor + 8);
            var nameBytes = directory.AsSpan(cursor + 46, nameLength);
            var compressed = (ulong)U32(directory, cursor + 20);
            var uncompressed = (ulong)U32(directory, cursor + 24);
            var localOffset = (ulong)U32(directory, cursor + 42);
            ReadZip64Values(directory.AsSpan(cursor + 46 + nameLength, extraLength),
                ref uncompressed, ref compressed, ref localOffset);

            if (AsciiEquals(nameBytes, "AndroidManifest.xml"))
            {
                if (manifest is not null)
                    throw new InspectionFormatException("duplicate_android_manifest");
                if ((flags & 0x0001) != 0)
                    throw new InspectionFormatException("encrypted_manifest_unsupported");
                manifest = new ZipEntry(
                    ToLong(localOffset), ToInt(compressed), ToInt(uncompressed), U16(directory, cursor + 10), flags);
            }
            else if (TryReadAbi(nameBytes, out var abi))
            {
                abis.Add(abi);
            }
            cursor += recordLength;
        }

        if (manifest is null)
            throw new InspectionFormatException("android_manifest_missing");
        if (manifest.UncompressedLength > MaximumManifestLength
            || manifest.CompressedLength > MaximumManifestLength)
            throw new InspectionFormatException("android_manifest_budget_exceeded");
        return new ApkArchive(manifest, [.. abis.Order(StringComparer.Ordinal)]);
    }

    private static async ValueTask<byte[]> ReadEntryAsync(
        IInstallerInspectionReader reader,
        ZipEntry entry,
        CancellationToken cancellationToken)
    {
        var header = new byte[30];
        await reader.ReadExactlyAsync(entry.LocalHeaderOffset, header, cancellationToken);
        if (U32(header, 0) != LocalHeaderSignature)
            throw new InspectionFormatException("invalid_manifest_entry");
        var dataOffset = checked(entry.LocalHeaderOffset + 30 + U16(header, 26) + U16(header, 28));
        var compressed = new byte[entry.CompressedLength];
        await reader.ReadExactlyAsync(dataOffset, compressed, cancellationToken);
        if (entry.CompressionMethod == 0)
        {
            if (compressed.Length != entry.UncompressedLength)
                throw new InspectionFormatException("invalid_manifest_entry");
            return compressed;
        }
        if (entry.CompressionMethod != 8)
            throw new InspectionFormatException("manifest_compression_unsupported");

        using var source = new MemoryStream(compressed, writable: false);
        using var deflate = new DeflateStream(source, CompressionMode.Decompress);
        var result = new byte[entry.UncompressedLength];
        var total = 0;
        while (total < result.Length)
        {
            var count = deflate.Read(result, total, result.Length - total);
            if (count == 0)
                throw new InspectionFormatException("invalid_compressed_manifest");
            total += count;
        }
        if (deflate.ReadByte() != -1)
            throw new InspectionFormatException("android_manifest_budget_exceeded");
        return result;
    }

    private static bool AsciiEquals(ReadOnlySpan<byte> bytes, string expected)
    {
        if (bytes.Length != expected.Length)
            return false;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != expected[index])
                return false;
        }
        return true;
    }

    private static bool TryReadAbi(ReadOnlySpan<byte> bytes, out string abi)
    {
        abi = string.Empty;
        if (bytes.Length < 6 || bytes[0] != 'l' || bytes[1] != 'i' || bytes[2] != 'b' || bytes[3] != '/')
            return false;
        var slash = bytes[4..].IndexOf((byte)'/');
        if (slash <= 0)
            return false;
        var segment = bytes.Slice(4, slash);
        foreach (var known in KnownAbis)
        {
            if (AsciiEquals(segment, known))
            {
                abi = known;
                return true;
            }
        }
        return false;
    }

    private static void ReadZip64Values(
        ReadOnlySpan<byte> extra,
        ref ulong uncompressed,
        ref ulong compressed,
        ref ulong localOffset)
    {
        if (uncompressed != uint.MaxValue && compressed != uint.MaxValue && localOffset != uint.MaxValue)
            return;
        var cursor = 0;
        while (cursor <= extra.Length - 4)
        {
            var id = U16(extra, cursor);
            var length = U16(extra, cursor + 2);
            cursor += 4;
            if (cursor > extra.Length - length)
                throw new InspectionFormatException("invalid_zip64");
            if (id == 1)
            {
                var values = extra.Slice(cursor, length);
                var valueCursor = 0;
                if (uncompressed == uint.MaxValue) uncompressed = NextU64(values, ref valueCursor);
                if (compressed == uint.MaxValue) compressed = NextU64(values, ref valueCursor);
                if (localOffset == uint.MaxValue) localOffset = NextU64(values, ref valueCursor);
                return;
            }
            cursor += length;
        }
        throw new InspectionFormatException("invalid_zip64");
    }

    private static ulong NextU64(ReadOnlySpan<byte> values, ref int cursor)
    {
        if (cursor > values.Length - 8)
            throw new InspectionFormatException("invalid_zip64");
        var value = U64(values, cursor);
        cursor += 8;
        return value;
    }

    private static int FindSignatureBackwards(ReadOnlySpan<byte> bytes, uint signature)
    {
        for (var index = bytes.Length - 4; index >= 0; index--)
        {
            if (U32(bytes, index) == signature)
                return index;
        }
        return -1;
    }

    private static int ToInt(ulong value)
    {
        if (value > int.MaxValue)
            throw new InspectionFormatException("entry_budget_exceeded");
        return (int)value;
    }

    private static long ToLong(ulong value)
    {
        if (value > long.MaxValue)
            throw new InspectionFormatException("invalid_archive_bounds");
        return (long)value;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));

    private static ulong U64(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(offset, 8));

    private sealed record ZipEntry(
        long LocalHeaderOffset,
        int CompressedLength,
        int UncompressedLength,
        ushort CompressionMethod,
        ushort Flags);

    private sealed record ApkArchive(ZipEntry Manifest, string[] Abis);
}

internal sealed record AndroidManifestMetadata(
    string? PackageId,
    uint? VersionCode,
    uint? VersionCodeMajor,
    string? VersionName,
    bool IsSplit,
    string[] Warnings);

internal static class AndroidBinaryManifest
{
    private const ushort XmlType = 0x0003;
    private const ushort StringPoolType = 0x0001;
    private const ushort StartElementType = 0x0102;
    private const byte TypeString = 0x03;
    private const byte TypeIntDec = 0x10;
    private const byte TypeIntHex = 0x11;
    private const uint Utf8Flag = 0x00000100;
    private const int MaximumStrings = 100_000;
    private const int MaximumChunks = 100_000;
    private const int MaximumDecodedCharacters = 1_000_000;
    private const string AndroidNamespace = "http://schemas.android.com/apk/res/android";
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding StrictUtf16 = new UnicodeEncoding(false, false, true);

    internal static AndroidManifestMetadata Read(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.Length < 8 || U16(span, 0) != XmlType || U16(span, 2) < 8 || U32(span, 4) != span.Length)
            throw new InspectionFormatException("invalid_android_manifest");

        string[]? strings = null;
        var cursor = (int)U16(span, 2);
        var chunks = 0;
        while (cursor < span.Length)
        {
            if (++chunks > MaximumChunks || cursor > span.Length - 8)
                throw new InspectionFormatException("android_manifest_budget_exceeded");
            var type = U16(span, cursor);
            var headerSize = U16(span, cursor + 2);
            var size = ToInt(U32(span, cursor + 4));
            if (headerSize < 8 || size < headerSize || cursor > span.Length - size)
                throw new InspectionFormatException("invalid_android_manifest");
            if (type == StringPoolType)
            {
                if (strings is not null)
                    throw new InspectionFormatException("invalid_android_manifest");
                strings = ReadStringPool(span.Slice(cursor, size));
            }
            else if (type == StartElementType)
            {
                if (strings is null)
                    throw new InspectionFormatException("invalid_android_manifest");
                var result = ReadManifestElement(span.Slice(cursor, size), strings);
                if (result is not null)
                    return result;
            }
            cursor += size;
        }
        throw new InspectionFormatException("manifest_root_missing");
    }

    private static AndroidManifestMetadata? ReadManifestElement(ReadOnlySpan<byte> chunk, string[] strings)
    {
        if (chunk.Length < 36 || U16(chunk, 2) < 16)
            throw new InspectionFormatException("invalid_android_manifest");
        var name = StringAt(strings, U32(chunk, 20));
        if (U32(chunk, 16) != uint.MaxValue || name != "manifest")
            return null;

        var attributeStart = U16(chunk, 24);
        var attributeSize = U16(chunk, 26);
        var attributeCount = U16(chunk, 28);
        if (attributeSize < 20 || attributeCount > 1024)
            throw new InspectionFormatException("invalid_android_manifest");
        var start = checked(16 + attributeStart);
        if (start > chunk.Length || (long)start + (long)attributeSize * attributeCount > chunk.Length)
            throw new InspectionFormatException("invalid_android_manifest");

        string? packageId = null;
        string? versionName = null;
        uint? versionCode = null;
        uint? versionCodeMajor = null;
        var isSplit = false;
        var warnings = new List<string>();
        for (var index = 0; index < attributeCount; index++)
        {
            var attribute = chunk.Slice(start + index * attributeSize, attributeSize);
            if (U16(attribute, 12) != 8 || attribute[14] != 0)
                throw new InspectionFormatException("invalid_android_manifest");
            var attributeName = StringAt(strings, U32(attribute, 4));
            var namespaceIndex = U32(attribute, 0);
            var isUnqualified = namespaceIndex == uint.MaxValue;
            var isAndroid = !isUnqualified && StringAt(strings, namespaceIndex) == AndroidNamespace;
            switch (attributeName)
            {
                case "package" when isUnqualified:
                    packageId = ReadStringValue(attribute, strings);
                    break;
                case "split" when isUnqualified:
                    isSplit = !string.IsNullOrEmpty(ReadStringValue(attribute, strings));
                    break;
                case "versionCode" when isAndroid:
                    versionCode = ReadIntegerValue(attribute, strings);
                    break;
                case "versionCodeMajor" when isAndroid:
                    versionCodeMajor = ReadIntegerValue(attribute, strings);
                    break;
                case "versionName" when isAndroid:
                    versionName = ReadStringValue(attribute, strings);
                    if (versionName is null)
                        warnings.Add("version_name_resource_unresolved");
                    break;
            }
        }
        if (string.IsNullOrWhiteSpace(packageId))
            warnings.Add("package_id_unavailable");
        versionName = versionName?.Trim();
        if (versionName is { Length: 0 or > 100 })
        {
            versionName = null;
            warnings.Add("display_version_invalid");
        }
        return new AndroidManifestMetadata(
            packageId, versionCode, versionCodeMajor, versionName, isSplit, [.. warnings]);
    }

    private static string[] ReadStringPool(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length < 28 || U16(chunk, 2) < 28)
            throw new InspectionFormatException("invalid_android_string_pool");
        var count = ToInt(U32(chunk, 8));
        var styleCount = ToInt(U32(chunk, 12));
        var flags = U32(chunk, 16);
        var stringsStart = ToInt(U32(chunk, 20));
        var stylesStart = ToInt(U32(chunk, 24));
        if (count > MaximumStrings || styleCount > MaximumStrings || stringsStart < 28
            || (long)28 + (long)(count + styleCount) * 4 > chunk.Length
            || stringsStart > chunk.Length || stylesStart > chunk.Length)
            throw new InspectionFormatException("invalid_android_string_pool");

        var result = new string[count];
        var decodedCharacters = 0;
        for (var index = 0; index < count; index++)
        {
            var offset = ToInt(U32(chunk, 28 + index * 4));
            var position = checked(stringsStart + offset);
            if (position >= chunk.Length)
                throw new InspectionFormatException("invalid_android_string_pool");
            result[index] = (flags & Utf8Flag) != 0
                ? ReadUtf8String(chunk, ref position)
                : ReadUtf16String(chunk, ref position);
            decodedCharacters = checked(decodedCharacters + result[index].Length);
            if (decodedCharacters > MaximumDecodedCharacters)
                throw new InspectionFormatException("android_string_pool_budget_exceeded");
        }
        return result;
    }

    private static string ReadUtf8String(ReadOnlySpan<byte> bytes, ref int position)
    {
        _ = ReadUtf8Length(bytes, ref position);
        var byteLength = ReadUtf8Length(bytes, ref position);
        if (byteLength < 0 || position > bytes.Length - byteLength - 1 || bytes[position + byteLength] != 0)
            throw new InspectionFormatException("invalid_android_string_pool");
        string result;
        try { result = StrictUtf8.GetString(bytes.Slice(position, byteLength)); }
        catch (DecoderFallbackException) { throw new InspectionFormatException("invalid_android_string_pool"); }
        position += byteLength + 1;
        return result;
    }

    private static int ReadUtf8Length(ReadOnlySpan<byte> bytes, ref int position)
    {
        if (position >= bytes.Length)
            throw new InspectionFormatException("invalid_android_string_pool");
        var first = bytes[position++];
        if ((first & 0x80) == 0)
            return first;
        if (position >= bytes.Length)
            throw new InspectionFormatException("invalid_android_string_pool");
        return ((first & 0x7f) << 8) | bytes[position++];
    }

    private static string ReadUtf16String(ReadOnlySpan<byte> bytes, ref int position)
    {
        var length = ReadUtf16Length(bytes, ref position);
        var byteLength = checked(length * 2);
        if (position > bytes.Length - byteLength - 2 || U16(bytes, position + byteLength) != 0)
            throw new InspectionFormatException("invalid_android_string_pool");
        string result;
        try { result = StrictUtf16.GetString(bytes.Slice(position, byteLength)); }
        catch (DecoderFallbackException) { throw new InspectionFormatException("invalid_android_string_pool"); }
        position += byteLength + 2;
        return result;
    }

    private static int ReadUtf16Length(ReadOnlySpan<byte> bytes, ref int position)
    {
        if (position > bytes.Length - 2)
            throw new InspectionFormatException("invalid_android_string_pool");
        var first = U16(bytes, position);
        position += 2;
        if ((first & 0x8000) == 0)
            return first;
        if (position > bytes.Length - 2)
            throw new InspectionFormatException("invalid_android_string_pool");
        var second = U16(bytes, position);
        position += 2;
        return ((first & 0x7fff) << 16) | second;
    }

    private static string? ReadStringValue(ReadOnlySpan<byte> attribute, string[] strings)
    {
        var raw = U32(attribute, 8);
        if (raw != uint.MaxValue)
            return StringAt(strings, raw);
        return attribute[15] == TypeString ? StringAt(strings, U32(attribute, 16)) : null;
    }

    private static uint? ReadIntegerValue(ReadOnlySpan<byte> attribute, string[] strings)
    {
        var type = attribute[15];
        if (type is TypeIntDec or TypeIntHex)
            return U32(attribute, 16);
        var value = ReadStringValue(attribute, strings);
        return uint.TryParse(value, out var parsed) ? parsed : null;
    }

    private static string StringAt(string[] strings, uint index)
    {
        if (index >= strings.Length)
            throw new InspectionFormatException("invalid_android_string_reference");
        return strings[index];
    }

    private static int ToInt(uint value)
    {
        if (value > int.MaxValue)
            throw new InspectionFormatException("android_manifest_budget_exceeded");
        return (int)value;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
}

