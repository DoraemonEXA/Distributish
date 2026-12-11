using Distributish.Storage;

namespace Distributish.Tests;

public sealed class InstallerInspectionTests
{
    [Fact]
    public async Task ApkMetadataProducesAndroidUniversalSuggestions()
    {
        var result = await Inspect("fixture.apk", InstallerFixtures.Apk());

        Assert.Equal(InstallerInspectionStatus.Detected, result.Status);
        Assert.Equal("apk", result.Format);
        Assert.Equal(InstallerInspectionConfidence.High, result.Confidence);
        Assert.Equal("android", result.SuggestedPlatform);
        Assert.Equal("universal", result.SuggestedArchitecture);
        Assert.Equal(125, result.SuggestedBuild);
        Assert.Equal("1.2.5", result.SuggestedDisplayVersion);
        Assert.Equal("com.example.fixture", result.PackageId);
        Assert.Equal(["arm64-v8a", "x86_64"], result.SupportedAbis);
        Assert.False(result.IsSplit);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task ApkCombinesVersionCodeMajorIntoLongBuild()
    {
        const long build = (3L << 32) | 27;
        var result = await Inspect("fixture.APK", InstallerFixtures.Apk(build, "3.27"), maximumRead: 7);

        Assert.Equal(build, result.SuggestedBuild);
        Assert.Equal("3.27", result.SuggestedDisplayVersion);
    }

    [Fact]
    public async Task SplitApkReportsMetadataWithoutAutomaticSuggestions()
    {
        var result = await Inspect("split.apk", InstallerFixtures.SplitApk());

        Assert.Equal(InstallerInspectionStatus.Detected, result.Status);
        Assert.True(result.IsSplit);
        Assert.Null(result.SuggestedPlatform);
        Assert.Null(result.SuggestedArchitecture);
        Assert.Null(result.SuggestedBuild);
        Assert.Null(result.SuggestedDisplayVersion);
        Assert.Contains("split_apk_unsupported", result.Warnings);
    }

    [Fact]
    public async Task ApkDoesNotSuggestDisplayVersionOutsideDraftLimit()
    {
        var result = await Inspect("fixture.apk", InstallerFixtures.Apk(version: new string('v', 101)));

        Assert.Null(result.SuggestedDisplayVersion);
        Assert.Contains("display_version_invalid", result.Warnings);
    }

    [Fact]
    public async Task ApkExtensionWithOtherBytesIsInvalidAndUnknownExtensionIsUnsupported()
    {
        var invalid = await Inspect("not-really.apk", "not a zip"u8.ToArray());
        var unsupported = await Inspect("archive.zip", InstallerFixtures.Apk());

        Assert.Equal(InstallerInspectionStatus.Invalid, invalid.Status);
        Assert.Null(invalid.SuggestedPlatform);
        Assert.Equal(InstallerInspectionStatus.Unsupported, unsupported.Status);
    }

    [Fact]
    public async Task ExeReadsProductVersionAndAdvisesItsPeArchitecture()
    {
        var result = await Inspect("setup.exe", InstallerFixtures.Exe(), maximumRead: 11);

        Assert.Equal(InstallerInspectionStatus.Detected, result.Status);
        Assert.Equal("exe", result.Format);
        Assert.Equal(InstallerInspectionConfidence.Advisory, result.Confidence);
        Assert.Equal("windows", result.SuggestedPlatform);
        Assert.Equal("x64", result.SuggestedArchitecture);
        Assert.Null(result.SuggestedBuild);
        Assert.Equal("2.5.7", result.SuggestedDisplayVersion);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task ExeFallsBackToSignedFixedProductVersionWithoutTreatingItAsBuild()
    {
        var result = await Inspect("setup.exe", InstallerFixtures.ExeWithFixedProductVersion());

        Assert.Equal(InstallerInspectionStatus.Detected, result.Status);
        Assert.Equal("7.6.5.4", result.SuggestedDisplayVersion);
        Assert.Null(result.SuggestedBuild);
        Assert.DoesNotContain("product_version_unavailable", result.Warnings);
    }

    [Fact]
    public async Task ExeReadsOnlyBoundedResourceTreeDataWhenResourceSectionIsLarge()
    {
        var result = await Inspect("setup.exe", InstallerFixtures.ExeWithLargeResourceSection());

        Assert.Equal(InstallerInspectionStatus.Detected, result.Status);
        Assert.Equal("2.5.7", result.SuggestedDisplayVersion);
    }

    [Fact]
    public async Task ExeRejectsDllEvenWhenItHasAnExeSuffix()
    {
        var bytes = InstallerFixtures.Exe();
        bytes[0x80 + 23] |= 0x20;

        var result = await Inspect("renamed.exe", bytes);

        Assert.Equal(InstallerInspectionStatus.Invalid, result.Status);
        Assert.Contains("pe_is_not_executable", result.Warnings);
    }

    [Theory]
    [InlineData(0x014c, "x86")]
    [InlineData(0xaa64, "arm64")]
    public async Task ExeMapsSupportedCoffMachines(int machine, string expected)
    {
        var result = await Inspect("setup.exe", InstallerFixtures.Exe((ushort)machine));

        Assert.Equal(expected, result.SuggestedArchitecture);
    }

    [Fact]
    public async Task ReaderIoFailurePropagatesForTheSchedulerToRecord()
    {
        var reader = new ThrowingReader(InstallerFixtures.Apk().LongLength);

        await Assert.ThrowsAsync<IOException>(async () =>
            await InstallerInspector.InspectAsync("fixture.apk", reader));
    }

    private static ValueTask<InstallerInspection> Inspect(string name, byte[] bytes, int maximumRead = int.MaxValue) =>
        InstallerInspector.InspectAsync(name, new MemoryReader(bytes, maximumRead));

    private sealed class MemoryReader(byte[] bytes, int maximumRead) : IInstallerInspectionReader
    {
        public long Length => bytes.LongLength;

        public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offset < 0 || offset >= bytes.LongLength)
                return ValueTask.FromResult(0);
            var count = (int)Math.Min(Math.Min(buffer.Length, maximumRead), bytes.LongLength - offset);
            bytes.AsMemory((int)offset, count).CopyTo(buffer);
            return ValueTask.FromResult(count);
        }
    }

    private sealed class ThrowingReader(long length) : IInstallerInspectionReader
    {
        public long Length => length;

        public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken) =>
            ValueTask.FromException<int>(new IOException("fixture failure"));
    }
}
