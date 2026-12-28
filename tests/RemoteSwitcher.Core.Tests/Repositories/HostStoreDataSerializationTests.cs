using System;
using System.Collections.Generic;
using System.Text.Json;
using RemoteSwitcher.Core.Models;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Repositories;

public class HostStoreDataSerializationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public void HostStoreData_DefaultValues_AreSetProperly()
    {
        var data = new HostStoreData();

        Assert.Equal(2, data.Version);
        Assert.Null(data.KeyVerificationHash);
        Assert.True((DateTime.UtcNow - data.UpdatedAtUtc).TotalSeconds < 5);
        Assert.NotNull(data.Groups);
        Assert.Empty(data.Groups);
        Assert.NotNull(data.Hosts);
        Assert.Empty(data.Hosts);
    }

    [Fact]
    public void HostStoreData_RoundTripSerialization_PreservesNewFields()
    {
        var expectedTime = new DateTime(2026, 8, 24, 12, 30, 0, DateTimeKind.Utc);
        var original = new HostStoreData
        {
            Version = 2,
            KeyVerificationHash = "sha256-hash-value-12345",
            UpdatedAtUtc = expectedTime,
            Groups = new List<HostGroup>
            {
                new() { Id = Guid.NewGuid(), Name = "Production", Order = 1 }
            },
            Hosts = new List<HostProfile>
            {
                new() { Id = Guid.NewGuid(), Name = "Server 1", Host = "192.168.1.100" }
            }
        };

        string json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<HostStoreData>(json, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.Version, deserialized.Version);
        Assert.Equal(original.KeyVerificationHash, deserialized.KeyVerificationHash);
        Assert.Equal(original.UpdatedAtUtc, deserialized.UpdatedAtUtc);
        Assert.Single(deserialized.Groups);
        Assert.Equal("Production", deserialized.Groups[0].Name);
        Assert.Single(deserialized.Hosts);
        Assert.Equal("Server 1", deserialized.Hosts[0].Name);
    }

    [Fact]
    public void HostStoreData_DeserializeLegacyJsonWithoutNewFields_SetsDefaults()
    {
        string legacyJson = @"{
            ""Version"": 2,
            ""Groups"": [],
            ""Hosts"": []
        }";

        var deserialized = JsonSerializer.Deserialize<HostStoreData>(legacyJson, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(2, deserialized.Version);
        Assert.Null(deserialized.KeyVerificationHash);
        Assert.True((DateTime.UtcNow - deserialized.UpdatedAtUtc).TotalSeconds < 5);
    }

    [Fact]
    public void AppSettings_DefaultValues_AreCorrect()
    {
        var settings = new AppSettings();

        Assert.True(settings.IsSidebarOpenDefault);
        Assert.True(settings.DefaultSmartSizing);
        Assert.True(settings.AutoConnectOnStartup);
    }

    [Fact]
    public void AppSettings_RoundTripSerialization_PreservesAllFields()
    {
        var original = new AppSettings
        {
            IsSidebarOpenDefault = false,
            DefaultSmartSizing = false,
            AutoConnectOnStartup = false
        };

        string json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.False(deserialized.IsSidebarOpenDefault);
        Assert.False(deserialized.DefaultSmartSizing);
        Assert.False(deserialized.AutoConnectOnStartup);
    }
}
