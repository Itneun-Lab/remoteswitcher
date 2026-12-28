using System;
using System.IO;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Update;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Update;

public sealed class UpdateSettingsTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task GetSettingsAsync_FileWrittenBeforeUpdates_LoadsDefaults()
    {
        var path = _folder.File("settings.json");
        await File.WriteAllTextAsync(path, """{ "IsSidebarOpenDefault": false, "SidebarWidth": 420 }""");

        var settings = await new SettingsRepository(path).GetSettingsAsync();

        Assert.Equal(420, settings.SidebarWidth);
        Assert.Equal(UpdateMode.Notify, settings.UpdateMode);
        Assert.Null(settings.LastUpdateCheck);
        Assert.Null(settings.FailedUpdateVersion);
    }

    [Fact]
    public async Task SaveSettingsAsync_UpdateSettings_RoundTripWithTheModeAsText()
    {
        var path = _folder.File("settings.json");
        var repository = new SettingsRepository(path);
        var checkedAt = new DateTimeOffset(2026, 3, 10, 12, 30, 0, TimeSpan.FromHours(9));
        var settings = await repository.GetSettingsAsync();
        settings.UpdateMode = UpdateMode.Auto;
        settings.LastUpdateCheck = checkedAt;
        settings.FailedUpdateVersion = "1.4.1";

        await repository.SaveSettingsAsync(settings);
        var loaded = await repository.GetSettingsAsync();

        Assert.Contains("\"UpdateMode\": \"Auto\"", await File.ReadAllTextAsync(path));
        Assert.Equal(UpdateMode.Auto, loaded.UpdateMode);
        Assert.Equal(checkedAt, loaded.LastUpdateCheck);
        Assert.Equal("1.4.1", loaded.FailedUpdateVersion);
    }
}
