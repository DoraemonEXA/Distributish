using System.Buffers.Binary;
using System.Text;

namespace Distributish.Storage;

internal static class PeInstallerInspector
{
    private const uint PeSignature = 0x00004550;
    private const int MaximumHeaderOffset = 4 * 1024 * 1024;
    private const int MaximumSections = 96;
    private const int MaximumVersionResourceLength = 1024 * 1024;
    private const int MaximumResourceEntries = 4096;

    internal static async ValueTask<InstallerInspection> InspectAsync(
        IInstallerInspectionReader reader,
        CancellationToken cancellationToken)
    {
        try
        {
            if (reader.Length < 64)
                throw new InspectionFormatException("invalid_pe");
            var dos = new byte[64];
            await reader.ReadExactlyAsync(0, dos, cancellationToken);
            if (U16(dos, 0) != 0x5a4d)
                throw new InspectionFormatException("invalid_pe");
            var peOffset = U32(dos, 0x3c);
            if (peOffset > MaximumHeaderOffset || peOffset > reader.Length - 24)
                throw new InspectionFormatException("invalid_pe");

            var coff = new byte[24];
            await reader.ReadExactlyAsync(peOffset, coff, cancellationToken);
            if (U32(coff, 0) != PeSignature)
                throw new InspectionFormatException("invalid_pe");
            var machine = U16(coff, 4);
            var sectionCount = U16(coff, 6);
            var optionalSize = U16(coff, 20);
            var characteristics = U16(coff, 22);
            if (sectionCount is 0 or > MaximumSections || optionalSize < 2 || optionalSize > 4096)
                throw new InspectionFormatException("invalid_pe");
            if ((characteristics & 0x0002) == 0 || (characteristics & 0x2000) != 0)
                throw new InspectionFormatException("pe_is_not_executable");

            var optional = new byte[optionalSize];
            await reader.ReadExactlyAsync(peOffset + 24, optional, cancellationToken);
            var magic = U16(optional, 0);
            var dataDirectoryOffset = magic switch
            {
                0x010b => 96,
                0x020b => 112,
                _ => throw new InspectionFormatException("invalid_pe")
            };
            if (optional.Length <= 69 || U16(optional, 68) is not (2 or 3))
                throw new InspectionFormatException("pe_subsystem_unsupported");

            var sectionsBytes = checked(sectionCount * 40);
            var sectionsBuffer = new byte[sectionsBytes];
            await reader.ReadExactlyAsync(peOffset + 24 + optionalSize, sectionsBuffer, cancellationToken);
            var sections = ReadSections(sectionsBuffer, reader.Length);
            string? productVersion = null;
            var warnings = new List<string>();

            if (optional.Length >= dataDirectoryOffset + 24)
            {
                var resourceRva = U32(optional, dataDirectoryOffset + 16);
                var resourceLength = U32(optional, dataDirectoryOffset + 20);
                if (resourceRva != 0 && resourceLength != 0)
                {
                    try
                    {
                        productVersion = await ReadProductVersionAsync(
                            reader, sections, resourceRva, resourceLength, cancellationToken);
                    }
                    catch (InspectionFormatException)
                    {
                        warnings.Add("invalid_version_resource");
                    }
                }
            }
            if (productVersion is null)
                warnings.Add("product_version_unavailable");

            var architecture = machine switch
            {
                0x014c => "x86",
                0x8664 => "x64",
                0xaa64 => "arm64",
                _ => null
            };
            if (architecture is null)
                warnings.Add("pe_architecture_unknown");

            return new InstallerInspection(
                InstallerInspectionStatus.Detected, "exe", InstallerInspectionConfidence.Advisory,
                "windows", architecture, null, productVersion, null, [], false, [.. warnings]);
        }
        catch (InspectionFormatException exception)
        {
            return new InstallerInspection(
                InstallerInspectionStatus.Invalid, "exe", InstallerInspectionConfidence.Advisory,
                null, null, null, null, null, [], false, [exception.Warning]);
        }
        catch (OverflowException)
        {
            return new InstallerInspection(
                InstallerInspectionStatus.Invalid, "exe", InstallerInspectionConfidence.Advisory,
                null, null, null, null, null, [], false, ["invalid_pe_bounds"]);
        }
    }

    private static Section[] ReadSections(ReadOnlySpan<byte> bytes, long fileLength)
    {
        var result = new Section[bytes.Length / 40];
        for (var index = 0; index < result.Length; index++)
        {
            var section = bytes.Slice(index * 40, 40);
            var virtualSize = U32(section, 8);
            var virtualAddress = U32(section, 12);
            var rawSize = U32(section, 16);
            var rawOffset = U32(section, 20);
            if (rawOffset > fileLength || rawSize > fileLength - rawOffset)
                throw new InspectionFormatException("invalid_pe_section");
            result[index] = new Section(virtualAddress, Math.Max(virtualSize, rawSize), rawOffset, rawSize);
        }
        return result;
    }

    private static async ValueTask<string?> ReadProductVersionAsync(
        IInstallerInspectionReader reader,
        Section[] sections,
        uint resourceRva,
        uint resourceLength,
        CancellationToken cancellationToken)
    {
        if (resourceLength < 16)
            throw new InspectionFormatException("invalid_version_resource");
        var directoryOffset = MapRva(sections, resourceRva, 16);
        var typeEntry = await FindDirectoryEntryAsync(
            reader, directoryOffset, resourceLength, 0, 16, cancellationToken);
        var nameDirectory = ChildDirectoryOffset(typeEntry);
        var nameEntry = await FirstDirectoryEntryAsync(
            reader, directoryOffset, resourceLength, nameDirectory, cancellationToken);
        var languageDirectory = ChildDirectoryOffset(nameEntry);
        var languageEntry = await FirstDirectoryEntryAsync(
            reader, directoryOffset, resourceLength, languageDirectory, cancellationToken);
        var target = U32(languageEntry, 4);
        if ((target & 0x80000000) != 0 || target > resourceLength - 16)
            throw new InspectionFormatException("invalid_version_resource");
        var dataEntry = new byte[16];
        await reader.ReadExactlyAsync(directoryOffset + target, dataEntry, cancellationToken);
        var versionRva = U32(dataEntry, 0);
        var versionLength = U32(dataEntry, 4);
        if (versionLength is 0 or > MaximumVersionResourceLength)
            throw new InspectionFormatException("pe_version_budget_exceeded");
        var versionOffset = MapRva(sections, versionRva, versionLength);
        var version = new byte[versionLength];
        await reader.ReadExactlyAsync(versionOffset, version, cancellationToken);
        return VersionInfo.ReadProductVersion(version);
    }

    private static async ValueTask<byte[]> FindDirectoryEntryAsync(
        IInstallerInspectionReader reader,
        long rootOffset,
        uint resourceLength,
        uint directoryRelativeOffset,
        uint id,
        CancellationToken cancellationToken)
    {
        var entries = await ReadDirectoryEntriesAsync(
            reader, rootOffset, resourceLength, directoryRelativeOffset, cancellationToken);
        for (var offset = 0; offset < entries.Length; offset += 8)
        {
            var name = U32(entries, offset);
            if (name == id)
                return entries.AsSpan(offset, 8).ToArray();
        }
        throw new InspectionFormatException("version_resource_missing");
    }

    private static async ValueTask<byte[]> FirstDirectoryEntryAsync(
        IInstallerInspectionReader reader,
        long rootOffset,
        uint resourceLength,
        uint directoryRelativeOffset,
        CancellationToken cancellationToken)
    {
        var entries = await ReadDirectoryEntriesAsync(
            reader, rootOffset, resourceLength, directoryRelativeOffset, cancellationToken);
        if (entries.Length == 0)
            throw new InspectionFormatException("version_resource_missing");
        return entries.AsSpan(0, 8).ToArray();
    }

    private static async ValueTask<byte[]> ReadDirectoryEntriesAsync(
        IInstallerInspectionReader reader,
        long rootOffset,
        uint resourceLength,
        uint directoryRelativeOffset,
        CancellationToken cancellationToken)
    {
        if (directoryRelativeOffset > resourceLength - 16)
            throw new InspectionFormatException("invalid_version_resource");
        var header = new byte[16];
        await reader.ReadExactlyAsync(rootOffset + directoryRelativeOffset, header, cancellationToken);
        var count = checked(U16(header, 12) + U16(header, 14));
        var entriesLength = checked(count * 8);
        if (count > MaximumResourceEntries || entriesLength > resourceLength - directoryRelativeOffset - 16)
            throw new InspectionFormatException("pe_resource_budget_exceeded");
        var entries = new byte[entriesLength];
        await reader.ReadExactlyAsync(rootOffset + directoryRelativeOffset + 16, entries, cancellationToken);
        return entries;
    }

    private static uint ChildDirectoryOffset(ReadOnlySpan<byte> entry)
    {
        var target = U32(entry, 4);
        if ((target & 0x80000000) == 0)
            throw new InspectionFormatException("invalid_version_resource");
        return target & 0x7fffffff;
    }

    private static long MapRva(Section[] sections, uint rva, uint length)
    {
        foreach (var section in sections)
        {
            if (rva < section.VirtualAddress)
                continue;
            var relative = (ulong)rva - section.VirtualAddress;
            if (relative <= section.RawSize && length <= section.RawSize - relative)
                return checked((long)(section.RawOffset + relative));
        }
        throw new InspectionFormatException("pe_rva_outside_sections");
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));

    private sealed record Section(uint VirtualAddress, uint VirtualSize, ulong RawOffset, ulong RawSize);
}

internal static class VersionInfo
{
    private const int MaximumBlocks = 1024;

    internal static string? ReadProductVersion(byte[] bytes)
    {
        var blocks = 0;
        var root = ReadBlock(bytes, 0, ref blocks);
        if (root.Key != "VS_VERSION_INFO")
            throw new InspectionFormatException("invalid_version_resource");
        var fixedProductVersion = ReadFixedProductVersion(bytes, root);
        foreach (var child in Children(bytes, root, ref blocks))
        {
            if (child.Key != "StringFileInfo")
                continue;
            foreach (var table in Children(bytes, child, ref blocks))
            {
                foreach (var value in Children(bytes, table, ref blocks))
                {
                    if (value.Key == "ProductVersion" && value.Type == 1)
                    {
                        var text = NormalizeDisplayVersion(ReadTextValue(bytes, value));
                        if (text is not null)
                            return text;
                    }
                }
            }
        }
        return fixedProductVersion;
    }

    private static string? ReadFixedProductVersion(ReadOnlySpan<byte> bytes, Block root)
    {
        const uint signature = 0xfeef04bd;
        const int fixedInfoLength = 52;
        if (root.Type != 0 || root.ValueByteLength < fixedInfoLength
            || U32(bytes, root.ValueOffset) != signature)
            return null;
        var mostSignificant = U32(bytes, root.ValueOffset + 16);
        var leastSignificant = U32(bytes, root.ValueOffset + 20);
        return $"{mostSignificant >> 16}.{mostSignificant & 0xffff}." +
               $"{leastSignificant >> 16}.{leastSignificant & 0xffff}";
    }

    private static string? NormalizeDisplayVersion(string? value)
    {
        value = value?.Trim();
        return value is { Length: > 0 and <= 100 } ? value : null;
    }

    private static IEnumerable<Block> Children(byte[] bytes, Block parent, ref int blocks)
    {
        var children = new List<Block>();
        var cursor = Align4(parent.ValueOffset + parent.ValueByteLength);
        var end = parent.Offset + parent.Length;
        while (cursor < end)
        {
            if (cursor > end - 2 || U16(bytes, cursor) == 0)
                break;
            var child = ReadBlock(bytes.AsSpan(0, end), cursor, ref blocks);
            children.Add(child);
            cursor = checked(cursor + Align4(child.Length));
        }
        return children;
    }

    private static Block ReadBlock(ReadOnlySpan<byte> bytes, int offset, ref int blocks)
    {
        if (++blocks > MaximumBlocks || offset < 0 || offset > bytes.Length - 6)
            throw new InspectionFormatException("pe_version_budget_exceeded");
        var length = U16(bytes, offset);
        var valueLength = U16(bytes, offset + 2);
        var type = U16(bytes, offset + 4);
        if (length < 8 || offset > bytes.Length - length)
            throw new InspectionFormatException("invalid_version_resource");
        var cursor = offset + 6;
        var key = ReadNullTerminated(bytes.Slice(0, offset + length), ref cursor);
        var valueOffset = Align4(cursor);
        var valueByteLength = type == 1 ? checked(valueLength * 2) : valueLength;
        if (valueOffset > offset + length || valueByteLength > offset + length - valueOffset)
            throw new InspectionFormatException("invalid_version_resource");
        return new Block(offset, length, valueLength, type, key, valueOffset, valueByteLength);
    }

    private static string? ReadTextValue(ReadOnlySpan<byte> bytes, Block block)
    {
        var value = Encoding.Unicode.GetString(bytes.Slice(block.ValueOffset, block.ValueByteLength));
        value = value.TrimEnd('\0').Trim();
        return value.Length == 0 ? null : value;
    }

    private static string ReadNullTerminated(ReadOnlySpan<byte> bytes, ref int cursor)
    {
        var start = cursor;
        while (cursor <= bytes.Length - 2)
        {
            if (U16(bytes, cursor) == 0)
            {
                var result = Encoding.Unicode.GetString(bytes.Slice(start, cursor - start));
                cursor += 2;
                return result;
            }
            cursor += 2;
        }
        throw new InspectionFormatException("invalid_version_resource");
    }

    private static int Align4(int value) => checked((value + 3) & ~3);

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));

    private sealed record Block(
        int Offset,
        int Length,
        int ValueLength,
        int Type,
        string Key,
        int ValueOffset,
        int ValueByteLength);
}
