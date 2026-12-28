using RemoteSwitcher.Core.Services;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Services;

public class HostAddressTests
{
    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5")]
    [InlineData("  pc1  ", "pc1")]
    [InlineData("DESKTOP-AB12", "DESKTOP-AB12")]
    [InlineData("my_pc", "my_pc")]
    [InlineData("내컴퓨터", "내컴퓨터")]
    [InlineData("host-1.example.com", "host-1.example.com")]
    [InlineData("::1", "::1")]
    [InlineData("[::1]", "::1")]
    [InlineData("fe80::1%12", "fe80::1%12")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    public void TryNormalize_Address_IsAcceptedWithoutAPort(string input, string expected)
    {
        Assert.True(HostAddress.TryNormalize(input, out string host, out int? port));
        Assert.Equal(expected, host);
        Assert.Null(port);
    }

    [Theory]
    [InlineData("10.0.0.5:3390", "10.0.0.5", 3390)]
    [InlineData(" pc1:47321 ", "pc1", 47321)]
    [InlineData("[2001:db8::1]:3390", "2001:db8::1", 3390)]
    public void TryNormalize_AddressWithPort_SplitsThem(string input, string expectedHost, int expectedPort)
    {
        Assert.True(HostAddress.TryNormalize(input, out string host, out int? port));
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("rdp://pc1")]
    [InlineData("pc 1")]
    [InlineData("pc1/share")]
    [InlineData("user@pc1")]
    [InlineData("pc1:")]
    [InlineData("pc1:0")]
    [InlineData("pc1:65536")]
    [InlineData("pc1:abc")]
    [InlineData(":3389")]
    [InlineData("a:b:c")]
    [InlineData("[::1")]
    [InlineData("[::1]3389")]
    [InlineData("[pc1]")]
    public void TryNormalize_NotAnAddress_IsRefused(string? input)
    {
        Assert.False(HostAddress.TryNormalize(input, out _, out _));
    }
}
