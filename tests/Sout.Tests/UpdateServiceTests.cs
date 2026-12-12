using Sout.Core.Shared;
using Xunit;

public class UpdateServiceTests
{
    // Asset order as GitHub returns it for v0.1.4-beta: alphabetical, so the ARM64
    // setup lands *before* the x64 setup.
    private static readonly UpdateAsset[] PublishedAssets =
    [
        new("checksums.txt", "https://example.test/checksums.txt"),
        new("Sout-0.1.4-beta-win-arm64-portable.zip", "https://example.test/arm64.zip"),
        new("Sout-0.1.4-beta-win-x64-portable.zip", "https://example.test/x64.zip"),
        new("Sout-Setup-0.1.4-beta-arm64.exe", "https://example.test/setup-arm64.exe"),
        new("Sout-Setup-0.1.4-beta.exe", "https://example.test/setup-x64.exe")
    ];

    [Theory]
    [InlineData("Sout-Setup-0.1.4-beta.exe", UpdateAssetArchitecture.Unknown)]
    [InlineData("Sout-Setup-0.1.4-beta-arm64.exe", UpdateAssetArchitecture.Arm64)]
    [InlineData("Sout-Setup-0.1.4-beta-x64.exe", UpdateAssetArchitecture.X64)]
    [InlineData("Sout-Setup-0.1.4-beta-win32.exe", UpdateAssetArchitecture.X86)]
    [InlineData("Sout-0.1.4-beta-win-arm64-portable.zip", UpdateAssetArchitecture.Arm64)]
    public void DetectsArchitectureFromAssetName(string name, UpdateAssetArchitecture expected)
    {
        Assert.Equal(expected, UpdateService.DetectAssetArchitecture(name));
    }

    [Fact]
    public void X64MachineGetsX64InstallerAndNotTheArm64One()
    {
        var picked = UpdateService.SelectInstallerUrl(PublishedAssets, UpdateAssetArchitecture.X64);
        Assert.Equal("https://example.test/setup-x64.exe", picked);
    }

    [Fact]
    public void Arm64MachineGetsArm64Installer()
    {
        var picked = UpdateService.SelectInstallerUrl(PublishedAssets, UpdateAssetArchitecture.Arm64);
        Assert.Equal("https://example.test/setup-arm64.exe", picked);
    }

    [Fact]
    public void UnlabelledInstallerStillWorksForOlderReleases()
    {
        UpdateAsset[] assets = [new("Sout-Setup-0.1.0.exe", "https://example.test/old.exe")];
        Assert.Equal("https://example.test/old.exe",
            UpdateService.SelectInstallerUrl(assets, UpdateAssetArchitecture.X64));
    }

    [Fact]
    public void NeverFallsBackToAnotherArchitecture()
    {
        UpdateAsset[] assets = [new("Sout-Setup-0.1.4-beta-arm64.exe", "https://example.test/setup-arm64.exe")];
        Assert.Null(UpdateService.SelectInstallerUrl(assets, UpdateAssetArchitecture.X64));
    }

    [Fact]
    public void IgnoresNonExecutableAssets()
    {
        UpdateAsset[] assets =
        [
            new("Sout-0.1.4-beta-win-x64-portable.zip", "https://example.test/x64.zip"),
            new("Sout-Setup-0.1.4-beta-arm64.exe", "https://example.test/setup-arm64.exe")
        ];
        Assert.Null(UpdateService.SelectInstallerUrl(assets, UpdateAssetArchitecture.X64));
    }
}
