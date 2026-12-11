using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Distributish.Tests;

internal static class InstallerFixtures
{
    internal static byte[] Apk(long build = 125, string version = "1.2.5") =>
        ApkCore(build, version, split: null);

    internal static byte[] SplitApk(long build = 125, string version = "1.2.5") =>
        ApkCore(build, version, split: "config.arm64_v8a");

    internal static byte[] Exe(ushort machine = 0x8664, string productVersion = "2.5.7") =>
        ExeCore(machine, productVersion, (9, 8, 7, 6));

    private static byte[] ExeCore(
        ushort machine,
        string? productVersion,
        (ushort Major, ushort Minor, ushort Patch, ushort Revision)? fixedProductVersion)
    {
        const int peOffset = 0x80;
        const int optionalSize = 240;
        const int resourceRawOffset = 0x200;
        const uint resourceRva = 0x1000;
        const int resourceDirectoryLength = 0x100;
        var version = VersionInfo(productVersion, fixedProductVersion);
        var file = new byte[resourceRawOffset + resourceDirectoryLength + version.Length];
        PutU16(file, 0, 0x5a4d);
        PutU32(file, 0x3c, peOffset);
        PutU32(file, peOffset, 0x00004550);
        PutU16(file, peOffset + 4, machine);
        PutU16(file, peOffset + 6, 1);
        PutU16(file, peOffset + 20, optionalSize);
        PutU16(file, peOffset + 22, 0x0002);
        var optional = peOffset + 24;
        PutU16(file, optional, 0x020b);
        PutU32(file, optional + 108, 16);
        PutU16(file, optional + 68, 2);
        PutU32(file, optional + 128, resourceRva);
        PutU32(file, optional + 132, resourceDirectoryLength);
        var section = optional + optionalSize;
        Encoding.ASCII.GetBytes(".rsrc\0\0\0").CopyTo(file, section);
        PutU32(file, section + 8, (uint)(resourceDirectoryLength + version.Length));
        PutU32(file, section + 12, resourceRva);
        PutU32(file, section + 16, (uint)(resourceDirectoryLength + version.Length));
        PutU32(file, section + 20, resourceRawOffset);

        var resource = file.AsSpan(resourceRawOffset, resourceDirectoryLength);
        PutU16(resource, 14, 1);
        PutU32(resource, 16, 16);
        PutU32(resource, 20, 0x80000018);
        PutU16(resource, 24 + 14, 1);
        PutU32(resource, 24 + 40 - 24, 1);
        PutU32(resource, 24 + 44 - 24, 0x80000030);
        PutU16(resource, 48 + 14, 1);
        PutU32(resource, 64, 1033);
        PutU32(resource, 68, 72);
        PutU32(resource, 72, resourceRva + resourceDirectoryLength);
        PutU32(resource, 76, (uint)version.Length);
        version.CopyTo(file, resourceRawOffset + resourceDirectoryLength);
        return file;
    }

    internal static byte[] ExeWithLargeResourceSection()
    {
        const int resourceLength = 5 * 1024 * 1024;
        var original = Exe();
        var result = new byte[0x200 + resourceLength];
        original.CopyTo(result, 0);
        PutU32(result, 0x80 + 24 + 132, resourceLength);
        var section = 0x80 + 24 + 240;
        PutU32(result, section + 8, resourceLength);
        PutU32(result, section + 16, resourceLength);
        return result;
    }

    internal static byte[] ExeWithFixedProductVersion(
        ushort major = 7,
        ushort minor = 6,
        ushort patch = 5,
        ushort revision = 4) =>
        ExeCore(0x8664, null, (major, minor, patch, revision));

    private static byte[] ApkCore(long build, string version, string? split)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifest = zip.CreateEntry("AndroidManifest.xml", CompressionLevel.SmallestSize);
            using (var stream = manifest.Open())
                stream.Write(BinaryManifest(build, version, split));
            using (zip.CreateEntry("lib/arm64-v8a/libfixture.so").Open()) { }
            using (zip.CreateEntry("lib/x86_64/libfixture.so").Open()) { }
            using (zip.CreateEntry("assets/é.txt").Open()) { }
        }
        return output.ToArray();
    }

    private static byte[] BinaryManifest(long build, string version, string? split)
    {
        if (build < 0)
            throw new ArgumentOutOfRangeException(nameof(build));
        var strings = new List<string>
        {
            "manifest", "package", "com.example.fixture", "versionCode",
            "versionCodeMajor", "versionName", version,
            "http://schemas.android.com/apk/res/android"
        };
        var androidNamespace = strings.IndexOf("http://schemas.android.com/apk/res/android");
        if (split is not null)
        {
            strings.Add("split");
            strings.Add(split);
        }

        var pool = StringPool(strings);
        var attributes = new List<byte[]>
        {
            StringAttribute(strings.IndexOf("package"), strings.IndexOf("com.example.fixture")),
            IntegerAttribute(strings.IndexOf("versionCode"), unchecked((uint)build), androidNamespace)
        };
        var major = (uint)((ulong)build >> 32);
        if (major != 0)
            attributes.Add(IntegerAttribute(strings.IndexOf("versionCodeMajor"), major, androidNamespace));
        attributes.Add(StringAttribute(strings.IndexOf("versionName"), strings.IndexOf(version), androidNamespace));
        if (split is not null)
            attributes.Add(StringAttribute(strings.IndexOf("split"), strings.IndexOf(split)));

        var start = new byte[36 + attributes.Count * 20];
        PutU16(start, 0, 0x0102);
        PutU16(start, 2, 16);
        PutU32(start, 4, (uint)start.Length);
        PutU32(start, 8, 1);
        PutU32(start, 12, uint.MaxValue);
        PutU32(start, 16, uint.MaxValue);
        PutU32(start, 20, 0);
        PutU16(start, 24, 20);
        PutU16(start, 26, 20);
        PutU16(start, 28, (ushort)attributes.Count);
        for (var index = 0; index < attributes.Count; index++)
            attributes[index].CopyTo(start, 36 + index * 20);

        var end = new byte[24];
        PutU16(end, 0, 0x0103);
        PutU16(end, 2, 16);
        PutU32(end, 4, (uint)end.Length);
        PutU32(end, 8, 1);
        PutU32(end, 12, uint.MaxValue);
        PutU32(end, 16, uint.MaxValue);

        var result = new byte[8 + pool.Length + start.Length + end.Length];
        PutU16(result, 0, 0x0003);
        PutU16(result, 2, 8);
        PutU32(result, 4, (uint)result.Length);
        pool.CopyTo(result, 8);
        start.CopyTo(result, 8 + pool.Length);
        end.CopyTo(result, 8 + pool.Length + start.Length);
        return result;
    }

    private static byte[] StringPool(IReadOnlyList<string> strings)
    {
        var encoded = new List<byte[]>();
        var offsets = new List<int>();
        var contentLength = 0;
        foreach (var value in strings)
        {
            var utf8 = Encoding.UTF8.GetBytes(value);
            if (value.Length >= 128 || utf8.Length >= 128)
                throw new InvalidOperationException("Fixture string is too long.");
            offsets.Add(contentLength);
            var item = new byte[utf8.Length + 3];
            item[0] = (byte)value.Length;
            item[1] = (byte)utf8.Length;
            utf8.CopyTo(item, 2);
            encoded.Add(item);
            contentLength += item.Length;
        }
        var stringsStart = 28 + strings.Count * 4;
        var size = Align4(stringsStart + contentLength);
        var result = new byte[size];
        PutU16(result, 0, 0x0001);
        PutU16(result, 2, 28);
        PutU32(result, 4, (uint)size);
        PutU32(result, 8, (uint)strings.Count);
        PutU32(result, 16, 0x100);
        PutU32(result, 20, (uint)stringsStart);
        for (var index = 0; index < offsets.Count; index++)
            PutU32(result, 28 + index * 4, (uint)offsets[index]);
        var cursor = stringsStart;
        foreach (var item in encoded)
        {
            item.CopyTo(result, cursor);
            cursor += item.Length;
        }
        return result;
    }

    private static byte[] StringAttribute(int name, int value, int namespaceIndex = -1)
    {
        var result = Attribute(name, namespaceIndex);
        PutU32(result, 8, (uint)value);
        result[15] = 0x03;
        PutU32(result, 16, (uint)value);
        return result;
    }

    private static byte[] IntegerAttribute(int name, uint value, int namespaceIndex = -1)
    {
        var result = Attribute(name, namespaceIndex);
        result[15] = 0x10;
        PutU32(result, 16, value);
        return result;
    }

    private static byte[] Attribute(int name, int namespaceIndex)
    {
        var result = new byte[20];
        PutU32(result, 0, namespaceIndex < 0 ? uint.MaxValue : (uint)namespaceIndex);
        PutU32(result, 4, (uint)name);
        PutU32(result, 8, uint.MaxValue);
        PutU16(result, 12, 8);
        return result;
    }

    private static byte[] VersionInfo(
        string? productVersion,
        (ushort Major, ushort Minor, ushort Patch, ushort Revision)? fixedProductVersion)
    {
        var fixedInfo = new byte[52];
        if (fixedProductVersion is { } fixedVersion)
        {
            PutU32(fixedInfo, 0, 0xfeef04bd);
            PutU32(fixedInfo, 16, ((uint)fixedVersion.Major << 16) | fixedVersion.Minor);
            PutU32(fixedInfo, 20, ((uint)fixedVersion.Patch << 16) | fixedVersion.Revision);
        }
        if (productVersion is null)
            return VersionBlock("VS_VERSION_INFO", 0, fixedInfo, []);
        var product = VersionBlock("ProductVersion", 1,
            Encoding.Unicode.GetBytes(productVersion + "\0"), []);
        var table = VersionBlock("040904B0", 1, [], [product]);
        var stringFileInfo = VersionBlock("StringFileInfo", 1, [], [table]);
        return VersionBlock("VS_VERSION_INFO", 0, fixedInfo, [stringFileInfo]);
    }

    private static byte[] VersionBlock(string key, ushort type, byte[] value, byte[][] children)
    {
        var keyBytes = Encoding.Unicode.GetBytes(key + "\0");
        var valueOffset = Align4(6 + keyBytes.Length);
        var childrenOffset = Align4(valueOffset + value.Length);
        var length = childrenOffset + children.Sum(child => Align4(child.Length));
        var result = new byte[length];
        PutU16(result, 0, (ushort)length);
        PutU16(result, 2, type == 1 ? (ushort)(value.Length / 2) : (ushort)value.Length);
        PutU16(result, 4, type);
        keyBytes.CopyTo(result, 6);
        value.CopyTo(result, valueOffset);
        var cursor = childrenOffset;
        foreach (var child in children)
        {
            child.CopyTo(result, cursor);
            cursor += Align4(child.Length);
        }
        return result;
    }

    private static int Align4(int value) => (value + 3) & ~3;

    private static void PutU16(Span<byte> bytes, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.Slice(offset, 2), value);

    private static void PutU32(Span<byte> bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.Slice(offset, 4), value);
}
