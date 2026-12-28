using System;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Services;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Services;

public class HostGroupNamesTests
{
    [Fact]
    public void Of_AfterARename_IsTheCurrentName()
    {
        var group = new HostGroup { Name = "새 이름" };
        var host = new HostProfile { GroupId = group.Id, Group = "옛 이름" };

        Assert.Equal("새 이름", HostGroupNames.Of(host, new[] { group }));
    }

    [Fact]
    public void Of_HostWhoseGroupIsGone_IsTheRootName()
    {
        var other = new HostGroup { Name = "Other" };

        Assert.Equal(HostGroupNames.Root, HostGroupNames.Of(new HostProfile { GroupId = Guid.NewGuid(), Group = "옛 이름" }, new[] { other }));
        Assert.Equal(HostGroupNames.Root, HostGroupNames.Of(new HostProfile { GroupId = null, Group = "옛 이름" }, new[] { other }));
    }
}
