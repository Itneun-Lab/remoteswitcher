using System;
using System.IO;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Repositories;

public class SettingsRepositoryTests : IDisposable
{
    private readonly string _tempFilePath;
    private readonly ISettingsRepository _repository;

    public SettingsRepositoryTests()
    {
        _tempFilePath = Path.Combine(Path.GetTempPath(), $"settings_test_{Guid.NewGuid():N}.json");
        _repository = new SettingsRepository(_tempFilePath);
    }

    public void Dispose()
    {
        // Remove the store file plus any .bak / .tmp / .corrupt-* siblings
        string dir = Path.GetDirectoryName(_tempFilePath)!;
        foreach (var file in Directory.GetFiles(dir, Path.GetFileName(_tempFilePath) + "*"))
        {
            try
            {
                File.Delete(file);
            }
            catch { }
        }
    }

    [Fact]
    public async Task GetSettingsAsync_WhenFileDoesNotExist_ReturnsDefaultSettings()
    {
        var settings = await _repository.GetSettingsAsync();
        Assert.NotNull(settings);
        Assert.True(settings.IsSidebarOpenDefault);
        Assert.True(settings.DefaultSmartSizing);
        Assert.True(settings.AutoConnectOnStartup);
    }

    [Fact]
    public async Task SaveSettingsAsync_PersistsAndLoadsCorrectly()
    {
        var newSettings = new AppSettings
        {
            IsSidebarOpenDefault = false,
            DefaultSmartSizing = false,
            AutoConnectOnStartup = false
        };

        await _repository.SaveSettingsAsync(newSettings);

        var loaded = await _repository.GetSettingsAsync();
        Assert.NotNull(loaded);
        Assert.False(loaded.IsSidebarOpenDefault);
        Assert.False(loaded.DefaultSmartSizing);
        Assert.False(loaded.AutoConnectOnStartup);
    }

    [Fact]
    public async Task CorruptFile_ReturnsDefaultsAndPreservesCorruptCopy()
    {
        await File.WriteAllTextAsync(_tempFilePath, "not json at all");

        var settings = await _repository.GetSettingsAsync();

        Assert.True(settings.IsSidebarOpenDefault);
        var corruptCopies = Directory.GetFiles(Path.GetDirectoryName(_tempFilePath)!, Path.GetFileName(_tempFilePath) + ".corrupt-*");
        Assert.Single(corruptCopies);
    }

    [Fact]
    public async Task LockedFile_ReturnsDefaultsAndRefusesToOverwriteRealSettings()
    {
        await _repository.SaveSettingsAsync(new AppSettings { SidebarWidth = 420 });

        using (new FileStream(_tempFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var defaults = await _repository.GetSettingsAsync();
            Assert.NotEqual(420, defaults.SidebarWidth);
        }

        // Saving the defaults it fell back to would wipe the user's settings
        await Assert.ThrowsAsync<IOException>(() => _repository.SaveSettingsAsync(new AppSettings()));
        Assert.Equal(420, (await _repository.GetSettingsAsync()).SidebarWidth);

        // After a successful read, saving works again
        await _repository.SaveSettingsAsync(new AppSettings { SidebarWidth = 360 });
        Assert.Equal(360, (await _repository.GetSettingsAsync()).SidebarWidth);
    }

    [Fact]
    public async Task Save_LeavesNoTempFile()
    {
        await _repository.SaveSettingsAsync(new AppSettings { SidebarWidth = 420 });

        Assert.False(File.Exists(_tempFilePath + ".tmp"));
        Assert.Equal(420, (await _repository.GetSettingsAsync()).SidebarWidth);
    }
}
