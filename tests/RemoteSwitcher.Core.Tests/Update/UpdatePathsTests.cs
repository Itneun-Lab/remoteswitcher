using System;
using System.IO;
using RemoteSwitcher.Core.Update;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Update;

public class UpdatePathsTests
{
    private const string Install = @"C:\Users\someone\AppData\Local\Programs\RemoteSwitcher";

    [Fact]
    public void IsInstalledCopy_SamePathInOtherCase_IsTrue()
    {
        var running = Path.Combine(Install, UpdatePaths.ExeName).ToUpperInvariant();

        Assert.True(UpdatePaths.IsInstalledCopy(running, Install));
    }

    [Theory]
    [InlineData(@"C:\Program Files\RemoteSwitcher\RemoteSwitcher.App.exe")]
    [InlineData(@"C:\Users\someone\AppData\Local\Programs\RemoteSwitcher\other.exe")]
    [InlineData(@"C:\Users\someone\AppData\Local\Programs\RemoteSwitcher\agent\RemoteSwitcher.App.exe")]
    [InlineData("")]
    [InlineData(null)]
    public void IsInstalledCopy_AnythingElse_IsFalse(string? running)
    {
        Assert.False(UpdatePaths.IsInstalledCopy(running, Install));
    }

    [Fact]
    public void IsInstalledCopy_PathWithDotDot_IsNormalizedFirst()
    {
        var running = Path.Combine(Install, "agent", "..", UpdatePaths.ExeName);

        Assert.True(UpdatePaths.IsInstalledCopy(running, Install));
    }

    [Fact]
    public void IsInstalledCopy_WithoutAFolder_ComparesWithThePerUserInstallFolder()
    {
        Assert.True(UpdatePaths.IsInstalledCopy(Path.Combine(UpdatePaths.InstallFolder, UpdatePaths.ExeName)));
    }

    [Fact]
    public void Folders_AreUnderLocalAppData()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.Equal(Path.Combine(local, "RemoteSwitcher", "updates"), UpdatePaths.Folder);
        Assert.Equal(Path.Combine(local, "Programs", "RemoteSwitcher"), UpdatePaths.InstallFolder);
        Assert.Equal(Path.Combine(UpdatePaths.Folder, "result.txt"), UpdatePaths.ResultPath);
        Assert.Equal(Path.Combine(UpdatePaths.Folder, "install.log"), UpdatePaths.InstallLogPath);
        Assert.Equal(Path.Combine(UpdatePaths.Folder, "update.log"), UpdatePaths.HelperLogPath);
        Assert.Equal(Path.Combine(UpdatePaths.Folder, "relaunch.flag"), UpdatePaths.RelaunchMarkerPath);
    }
}
