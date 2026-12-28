using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Services;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Services;

public class HostSearchTests
{
    private static readonly HostProfile Host = new() { Name = "Web Server", Host = "web01", Notes = "결제 API\r\nBackup at 02:00" };

    [Theory]
    [InlineData("web ser")]
    [InlineData("web01:3390")]
    [InlineData("운영")]
    [InlineData("결제")]
    [InlineData("backup AT")]
    public void Matches_NameShownAddressGroupOrMemo_IgnoringCase(string term)
    {
        Assert.True(HostSearch.Matches(Host, "web01:3390", "운영", term));
    }

    [Fact]
    public void Matches_TermNowhere_IsFalse()
    {
        Assert.False(HostSearch.Matches(Host, "web01:3390", "운영", "database"));
    }

    [Fact]
    public void Matches_NullMemo_IsTreatedAsEmpty()
    {
        var host = new HostProfile { Name = "A", Notes = null! };

        Assert.False(HostSearch.Matches(host, "a", "기본", "memo"));
    }
}
