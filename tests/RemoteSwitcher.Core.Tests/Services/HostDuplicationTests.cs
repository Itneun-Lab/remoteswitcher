using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Services;
using RemoteSwitcher.Core.Tests.Models;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Services;

public class HostDuplicationTests
{
    [Fact]
    public void CreateDraft_CopiesEverySettingButIdNameAndConnectOnStartup()
    {
        var source = HostProfileTests.FullyConfigured();

        var draft = HostDuplication.CreateDraft(source, new[] { source });

        Assert.NotEqual(source.Id, draft.Id);
        Assert.NotEqual(Guid.Empty, draft.Id);
        Assert.Equal("웹서버 (복사본)", draft.Name);
        Assert.False(draft.ConnectOnStartup);
        Assert.True(source.ConnectOnStartup);
        Assert.NotSame(source.Live, draft.Live);

        // Everything else is the source's, the stored password cipher text included
        draft.Id = source.Id;
        draft.Name = source.Name;
        draft.ConnectOnStartup = true;
        Assert.Equal(JsonSerializer.Serialize(source), JsonSerializer.Serialize(draft));
    }

    [Theory]
    [InlineData(new string[0], "web (복사본)")]
    [InlineData(new[] { "web" }, "web (복사본)")]
    [InlineData(new[] { "web (복사본)" }, "web (복사본 2)")]
    [InlineData(new[] { "WEB (복사본)", "web (복사본 2)" }, "web (복사본 3)")]
    [InlineData(new[] { "web (복사본 2)" }, "web (복사본)")]
    public void CopyName_TakesTheFirstFreeNumber(string[] existing, string expected)
    {
        Assert.Equal(expected, HostDuplication.CopyName("web", existing));
    }

    [Theory]
    [InlineData("web (복사본)", new[] { "web", "web (복사본)" }, "web (복사본 2)")]
    [InlineData("web (복사본 2)", new[] { "web (복사본)", "web (복사본 2)" }, "web (복사본 3)")]
    [InlineData("web (복사본) (복사본)", new[] { "web (복사본) (복사본)" }, "web (복사본)")]
    [InlineData("web (복사본) 서버", new string[0], "web (복사본) 서버 (복사본)")]
    [InlineData("(복사본)", new[] { "(복사본)" }, "(복사본) (복사본)")]
    public void CopyName_OfACopy_NumbersFromTheBaseName(string source, string[] existing, string expected)
    {
        Assert.Equal(expected, HostDuplication.CopyName(source, existing));
    }

    [Theory]
    [InlineData("web01", 47321, "FP")]
    [InlineData("WEB01", 47321, "FP")]
    [InlineData(" web01 ", 47321, "FP")]
    [InlineData("web02", 47321, null)]
    [InlineData("web01", 47322, null)]
    public void Finish_KeepsTheFingerprintOnlyForTheSameRemoteTool(string host, int agentPort, string? expected)
    {
        var source = new HostProfile { Host = "web01", AgentPort = 47321, AgentCertFingerprint = "FP" };
        var edited = source.Clone();
        edited.Host = host;
        edited.AgentPort = agentPort;

        Assert.Equal(expected, HostDuplication.Finish(source, edited).AgentCertFingerprint);
    }

    [Fact]
    public void Finish_FingerprintResetInTheDialog_StaysReset()
    {
        var source = new HostProfile { Host = "web01", AgentCertFingerprint = "FP" };
        var edited = source.Clone();
        edited.AgentCertFingerprint = null;

        Assert.Null(HostDuplication.Finish(source, edited).AgentCertFingerprint);
    }

    [Fact]
    public void Finish_GivesTheCopyItsOwnLiveSettings()
    {
        var source = HostProfileTests.FullyConfigured();
        var edited = source.Clone();
        edited.Live = null; // the dialog does not carry them

        var result = HostDuplication.Finish(source, edited);

        Assert.NotSame(source.Live, result.Live);
        Assert.Equal(JsonSerializer.Serialize(source.Live), JsonSerializer.Serialize(result.Live));
    }

    [Fact]
    public void LayoutAfter_PutsTheCopyRightAfterItsSource()
    {
        var group = new HostGroup { Name = "g" };
        var first = new HostProfile { Name = "a", GroupId = group.Id, Order = 0 };
        var source = new HostProfile { Name = "b", GroupId = group.Id, Order = 1 };
        var last = new HostProfile { Name = "c", GroupId = group.Id, Order = 2 };
        var copy = new HostProfile { Name = "b (복사본)", GroupId = group.Id, Order = 3 };
        var elsewhere = new HostProfile { Name = "root", Order = 0 };
        var store = new HostStoreData { Groups = { group }, Hosts = { last, copy, elsewhere, first, source } };

        var layout = HostDuplication.LayoutAfter(store, source.Id, copy.Id);

        Assert.Equal(new[] { first.Id, source.Id, copy.Id, last.Id }, layout.Select(e => e.Id));
        Assert.Equal(new[] { 0, 1, 2, 3 }, layout.Select(e => e.Order));
        Assert.All(layout, e => Assert.Equal(group.Id, e.ParentId));
    }

    [Fact]
    public void LayoutAfter_CopyMovedToAnotherGroup_ChangesNothing()
    {
        var group = new HostGroup { Name = "g" };
        var source = new HostProfile { Name = "a" };
        var copy = new HostProfile { Name = "a (복사본)", GroupId = group.Id };
        var store = new HostStoreData { Groups = { group }, Hosts = { source, copy } };

        Assert.Empty(HostDuplication.LayoutAfter(store, source.Id, copy.Id));
    }

    [Fact]
    public async Task LayoutAfter_AppliedToTheStore_KeepsTiedSiblingsInTheShownOrder()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hosts_test_{Guid.NewGuid():N}.json");
        try
        {
            var repository = new HostProfileRepository(path);
            // All at order 0, as hosts of old files are: the list shows them by name
            var source = new HostProfile { Name = "a", Host = "h" };
            await repository.SaveAsync(new HostProfile { Name = "c", Host = "h" });
            await repository.SaveAsync(source);
            await repository.SaveAsync(new HostProfile { Name = "b", Host = "h" });
            var copy = new HostProfile { Name = "a (복사본)", Host = "h", Order = 1 };
            await repository.SaveAsync(copy);

            var layout = HostDuplication.LayoutAfter(await repository.GetStoreDataAsync(), source.Id, copy.Id);
            await repository.UpdateLayoutAsync([], layout);

            var shown = (await repository.GetAllAsync()).OrderBy(h => h.Order).ThenBy(h => h.Name);
            Assert.Equal(new[] { "a", "a (복사본)", "b", "c" }, shown.Select(h => h.Name));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
