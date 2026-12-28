using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Services;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Services;

public class HostSignInTests
{
    private static HostProfile Host() => new()
    {
        Name = "서버",
        Host = "pc1.example",
        Port = 3389,
        AgentPort = 47321,
        Username = "admin",
        EncryptedPassword = "enc-1",
        Group = "기본",
        Order = 1
    };

    [Fact]
    public void SameSignIn_IsNotAChange_EvenWhenOtherFieldsDiffer()
    {
        var after = Host();
        after.Name = "새 이름";
        after.Group = "다른 그룹";
        after.GroupId = System.Guid.NewGuid();
        after.Order = 9;
        after.Mode = ConnectionMode.Live;
        after.SmartSizing = false;
        after.AgentCertFingerprint = "AB";

        Assert.False(HostSignIn.Changed(Host(), after));
    }

    [Fact]
    public void HostAndUserNames_IgnoreCase()
    {
        var after = Host();
        after.Host = "PC1.EXAMPLE";
        after.Username = "Admin";

        Assert.False(HostSignIn.Changed(Host(), after));
    }

    [Theory]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("agentPort")]
    [InlineData("user")]
    [InlineData("password")]
    [InlineData("passwordCleared")]
    public void SignInFields_AreAChange(string field)
    {
        var after = Host();
        switch (field)
        {
            case "host": after.Host = "pc2.example"; break;
            case "port": after.Port = 3390; break;
            case "agentPort": after.AgentPort = 47322; break;
            case "user": after.Username = "other"; break;
            case "password": after.EncryptedPassword = "enc-2"; break;
            case "passwordCleared": after.EncryptedPassword = string.Empty; break;
        }

        Assert.True(HostSignIn.Changed(Host(), after));
    }
}
