using System;
using System.Text.Json;
using RemoteSwitcher.Core.Models;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Models;

public class HostProfileTests
{
    /// <summary>Every property differs from a new profile's, so a property that is not copied shows.</summary>
    internal static HostProfile FullyConfigured() => new()
    {
        Id = Guid.NewGuid(),
        Name = "웹서버",
        Host = "web01",
        Port = 3390,
        Username = "admin",
        EncryptedPassword = "cipher-text",
        ColorTag = "#F44336",
        Group = "운영",
        GroupId = Guid.NewGuid(),
        Order = 4,
        SmartSizing = false,
        ConnectToConsole = true,
        ConnectOnStartup = true,
        RedirectClipboard = false,
        RedirectDrives = true,
        Mode = ConnectionMode.Live,
        AgentPort = 50001,
        AgentCertFingerprint = "FP",
        Live = new LiveSettings { ViewOnly = true, Quality = 2, UseJpeg = true, AudioEnabled = false, ActualSize = true, MonitorIndex = 1 },
        Notes = "첫 줄\r\n둘째 줄"
    };

    [Fact]
    public void Clone_CopiesEverySetting()
    {
        var source = FullyConfigured();
        var untouched = new HostProfile();
        foreach (var property in typeof(HostProfile).GetProperties())
        {
            Assert.False(Equals(property.GetValue(untouched), property.GetValue(source)),
                $"FullyConfigured() does not set {property.Name}");
        }

        var clone = source.Clone();

        Assert.NotSame(source, clone);
        Assert.Equal(JsonSerializer.Serialize(source), JsonSerializer.Serialize(clone));
    }

    [Fact]
    public void Clone_HasItsOwnLiveSettings()
    {
        var source = FullyConfigured();

        var clone = source.Clone();
        clone.Live!.Quality = 0;

        Assert.NotSame(source.Live, clone.Live);
        Assert.Equal(2, source.Live!.Quality);
    }

    [Fact]
    public void Clone_WithoutLiveSettings_HasNone()
    {
        Assert.Null(new HostProfile().Clone().Live);
    }
}
