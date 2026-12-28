using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Repositories;

public class HostProfileRepositoryTests : IDisposable
{
    private readonly string _tempFilePath;
    private readonly IHostProfileRepository _repository;

    public HostProfileRepositoryTests()
    {
        _tempFilePath = Path.Combine(Path.GetTempPath(), $"hosts_test_{Guid.NewGuid():N}.json");
        _repository = new HostProfileRepository(_tempFilePath);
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
    public async Task Save_FromTwoRepositoriesOnTheSameFile_AtOnce_NeverFails()
    {
        // Two app processes each have their own lock; the temp file they write through must not collide
        var other = new HostProfileRepository(_tempFilePath);
        var saves = Enumerable.Range(0, 40).Select(i =>
            Task.Run(() => (i % 2 == 0 ? _repository : other).SaveAsync(new HostProfile { Name = $"H{i}", Host = $"10.0.0.{i}" })));

        await Task.WhenAll(saves);

        Assert.NotEmpty(await new HostProfileRepository(_tempFilePath).GetAllAsync());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_tempFilePath)!, Path.GetFileName(_tempFilePath) + "*.tmp"));
    }

    [Fact]
    public async Task GetAllAsync_FileWrittenBeforeMemosExisted_ReadsEmptyNotes()
    {
        await File.WriteAllTextAsync(_tempFilePath,
            "{ \"Version\": 2, \"Groups\": [], \"Hosts\": [ { \"Name\": \"Old\", \"Host\": \"10.0.0.9\" } ] }");

        var host = Assert.Single(await _repository.GetAllAsync());

        Assert.Equal("Old", host.Name);
        Assert.Equal(string.Empty, host.Notes);
    }

    [Fact]
    public async Task SaveAsync_MultiLineNotes_AreReadBack()
    {
        var host = new HostProfile { Name = "A", Host = "10.0.0.1", Notes = "첫 줄\r\n  \"둘째\" 줄" };
        await _repository.SaveAsync(host);

        var reread = await new HostProfileRepository(_tempFilePath).GetByIdAsync(host.Id);

        Assert.Equal("첫 줄\r\n  \"둘째\" 줄", reread!.Notes);
    }

    [Fact]
    public async Task GetAllAsync_WhenFileDoesNotExist_ReturnsEmptyList()
    {
        var list = await _repository.GetAllAsync();
        Assert.NotNull(list);
        Assert.Empty(list);
    }

    [Fact]
    public async Task SaveAndGetAll_ReturnsSavedProfiles()
    {
        var profile1 = new HostProfile { Name = "Server A", Host = "192.168.1.10" };
        var profile2 = new HostProfile { Name = "Server B", Host = "192.168.1.20" };

        await _repository.SaveAsync(profile1);
        await _repository.SaveAsync(profile2);

        var list = await _repository.GetAllAsync();
        Assert.Equal(2, list.Count);
        Assert.Contains(list, p => p.Name == "Server A" && p.Host == "192.168.1.10");
        Assert.Contains(list, p => p.Name == "Server B" && p.Host == "192.168.1.20");
    }

    [Fact]
    public async Task GetByIdAsync_ReturnsMatchingProfile_OrNull()
    {
        var profile = new HostProfile { Name = "Specific Server", Host = "10.0.0.5" };
        await _repository.SaveAsync(profile);

        var found = await _repository.GetByIdAsync(profile.Id);
        Assert.NotNull(found);
        Assert.Equal("Specific Server", found.Name);

        var notFound = await _repository.GetByIdAsync(Guid.NewGuid());
        Assert.Null(notFound);
    }

    [Fact]
    public async Task Delete_RemovesProfile()
    {
        var profile = new HostProfile { Name = "To Delete", Host = "10.0.0.1" };
        await _repository.SaveAsync(profile);

        var listBefore = await _repository.GetAllAsync();
        Assert.Single(listBefore);

        await _repository.DeleteAsync(profile.Id);

        var listAfter = await _repository.GetAllAsync();
        Assert.Empty(listAfter);
    }

    [Fact]
    public async Task Delete_NonExistent_DoesNotThrow()
    {
        await _repository.DeleteAsync(Guid.NewGuid());
        var list = await _repository.GetAllAsync();
        Assert.Empty(list);
    }

    [Fact]
    public async Task Update_ExistingProfile_UpdatesProperties()
    {
        var profile = new HostProfile { Name = "Initial", Host = "10.0.0.1" };
        await _repository.SaveAsync(profile);

        profile.Name = "Updated Name";
        profile.Port = 3390;
        await _repository.SaveAsync(profile);

        var updated = await _repository.GetByIdAsync(profile.Id);
        Assert.NotNull(updated);
        Assert.Equal("Updated Name", updated.Name);
        Assert.Equal(3390, updated.Port);
    }

    [Fact]
    public async Task CorruptedFile_GetAllAsync_ReturnsEmptyListWithoutCrashing()
    {
        await File.WriteAllTextAsync(_tempFilePath, "{ invalid json ]");
        var list = await _repository.GetAllAsync();
        Assert.NotNull(list);
        Assert.Empty(list);
    }

    [Fact]
    public async Task GroupManagement_SaveAndGetAllGroups_ReturnsGroups()
    {
        var parentGroup = new HostGroup { Name = "인프라", ParentId = null };
        await _repository.SaveGroupAsync(parentGroup);

        var childGroup = new HostGroup { Name = "운영 DB", ParentId = parentGroup.Id };
        await _repository.SaveGroupAsync(childGroup);

        var groups = await _repository.GetAllGroupsAsync();
        Assert.Equal(2, groups.Count);

        var foundChild = await _repository.GetGroupByIdAsync(childGroup.Id);
        Assert.NotNull(foundChild);
        Assert.Equal(parentGroup.Id, foundChild.ParentId);
    }

    [Fact]
    public async Task DeleteGroup_WithoutDeleteChildren_ReparentsSubGroupsAndHosts()
    {
        var parent = new HostGroup { Name = "상위 그룹" };
        await _repository.SaveGroupAsync(parent);

        var childGroup = new HostGroup { Name = "하위 그룹", ParentId = parent.Id };
        await _repository.SaveGroupAsync(childGroup);

        var hostInParent = new HostProfile { Name = "Parent Host", Host = "1.1.1.1", GroupId = parent.Id };
        await _repository.SaveAsync(hostInParent);

        // Delete parent without cascade
        await _repository.DeleteGroupAsync(parent.Id, deleteChildHostsAndGroups: false);

        var groups = await _repository.GetAllGroupsAsync();
        Assert.Single(groups);
        Assert.Equal(childGroup.Id, groups[0].Id);
        Assert.Null(groups[0].ParentId); // reparented to null

        var updatedHost = await _repository.GetByIdAsync(hostInParent.Id);
        Assert.NotNull(updatedHost);
        Assert.Null(updatedHost.GroupId); // reparented to null
    }

    [Fact]
    public async Task DeleteGroup_WithDeleteChildren_CascadesDeletion()
    {
        var parent = new HostGroup { Name = "상위 그룹" };
        await _repository.SaveGroupAsync(parent);

        var childGroup = new HostGroup { Name = "하위 그룹", ParentId = parent.Id };
        await _repository.SaveGroupAsync(childGroup);

        var hostInChild = new HostProfile { Name = "Child Host", Host = "1.1.1.2", GroupId = childGroup.Id };
        await _repository.SaveAsync(hostInChild);

        // Delete parent with cascade
        await _repository.DeleteGroupAsync(parent.Id, deleteChildHostsAndGroups: true);

        var groups = await _repository.GetAllGroupsAsync();
        Assert.Empty(groups);

        var hosts = await _repository.GetAllAsync();
        Assert.Empty(hosts);
    }

    [Fact]
    public async Task LegacyV1Migration_AutomaticallyCreatesGroupsAndAssignsGroupIds()
    {
        string legacyJson = @"[
            { ""Name"": ""Web 1"", ""Host"": ""10.0.0.1"", ""Group"": ""웹서버"" },
            { ""Name"": ""Web 2"", ""Host"": ""10.0.0.2"", ""Group"": ""웹서버"" },
            { ""Name"": ""DB 1"", ""Host"": ""10.0.0.3"", ""Group"": ""DB서버"" }
        ]";

        await File.WriteAllTextAsync(_tempFilePath, legacyJson);

        var hosts = await _repository.GetAllAsync();
        Assert.Equal(3, hosts.Count);

        var groups = await _repository.GetAllGroupsAsync();
        Assert.Equal(2, groups.Count);
        Assert.Contains(groups, g => g.Name == "웹서버");
        Assert.Contains(groups, g => g.Name == "DB서버");

        var webGroup = groups.First(g => g.Name == "웹서버");
        Assert.All(hosts.Where(h => h.Name.StartsWith("Web")), h => Assert.Equal(webGroup.Id, h.GroupId));
    }

    [Fact]
    public async Task CorruptFile_WithValidBackup_LoadsBackupAndPreservesCorruptCopy()
    {
        await _repository.SaveAsync(new HostProfile { Name = "Keep Me", Host = "10.0.0.9" });
        await _repository.SaveAsync(new HostProfile { Name = "Second", Host = "10.0.0.10" }); // .bak now holds "Keep Me"

        await File.WriteAllTextAsync(_tempFilePath, "{ this is not json");

        var hosts = await _repository.GetAllAsync();

        Assert.Contains(hosts, h => h.Name == "Keep Me");
        var corruptCopies = Directory.GetFiles(Path.GetDirectoryName(_tempFilePath)!, Path.GetFileName(_tempFilePath) + ".corrupt-*");
        Assert.Single(corruptCopies);
        Assert.Equal("{ this is not json", await File.ReadAllTextAsync(corruptCopies[0]));
    }

    private string[] CorruptCopies() =>
        Directory.GetFiles(Path.GetDirectoryName(_tempFilePath)!, Path.GetFileName(_tempFilePath) + ".corrupt-*");

    [Fact]
    public async Task RecoveryNotice_AfterRestoringFromBackup_IsGivenOnce()
    {
        await _repository.SaveAsync(new HostProfile { Name = "Keep Me", Host = "10.0.0.9" });
        await _repository.SaveAsync(new HostProfile { Name = "Second", Host = "10.0.0.10" });
        await File.WriteAllTextAsync(_tempFilePath, "{ this is not json");

        await _repository.GetAllAsync();
        await _repository.GetAllAsync();
        var notice = _repository.TakeRecoveryNotice();
        await _repository.GetAllAsync();

        Assert.NotNull(notice);
        Assert.True(notice.RestoredFromBackup);
        Assert.Equal(Assert.Single(CorruptCopies()), notice.CorruptCopyPath);
        Assert.Null(_repository.TakeRecoveryNotice());
    }

    [Fact]
    public async Task RecoveryNotice_WithoutBackup_SaysTheListStartedEmpty()
    {
        await File.WriteAllTextAsync(_tempFilePath, "{ \"Hosts\": [ broken");

        Assert.Empty(await _repository.GetAllAsync());
        var notice = _repository.TakeRecoveryNotice();

        Assert.NotNull(notice);
        Assert.False(notice.RestoredFromBackup);
        Assert.Equal(Assert.Single(CorruptCopies()), notice.CorruptCopyPath);
    }

    [Fact]
    public async Task RecoveryNotice_EmptyFile_HasNoCopy()
    {
        await File.WriteAllTextAsync(_tempFilePath, "");

        await _repository.GetAllAsync();

        Assert.Equal(new HostStoreRecovery(false, null), _repository.TakeRecoveryNotice());
    }

    [Fact]
    public async Task RecoveryNotice_HealthyOrMissingFile_IsNull()
    {
        await _repository.GetAllAsync();
        Assert.Null(_repository.TakeRecoveryNotice());

        await _repository.SaveAsync(new HostProfile { Name = "A", Host = "10.0.0.1" });
        await _repository.GetAllAsync();
        Assert.Null(_repository.TakeRecoveryNotice());
    }

    [Fact]
    public async Task CorruptCopy_IsNotRepeatedForTheSameContent_ButIsMadeForNewDamage()
    {
        await File.WriteAllTextAsync(_tempFilePath, "{ broken");
        await _repository.GetAllAsync();
        await Task.Delay(1100); // a later read would get another time stamp
        await _repository.GetAllAsync();
        var afterRestart = new HostProfileRepository(_tempFilePath);
        await afterRestart.GetAllAsync();

        Assert.Single(CorruptCopies());
        Assert.Equal(CorruptCopies()[0], afterRestart.TakeRecoveryNotice()!.CorruptCopyPath);

        await File.WriteAllTextAsync(_tempFilePath, "{ broken differently");
        await _repository.GetAllAsync();

        Assert.Equal(2, CorruptCopies().Length);
    }

    [Fact]
    public async Task CorruptFile_SaveAfterwards_DoesNotDestroyCorruptContent()
    {
        await File.WriteAllTextAsync(_tempFilePath, "{ \"Hosts\": [ broken");

        await _repository.SaveAsync(new HostProfile { Name = "New", Host = "10.0.0.1" });

        var corruptCopies = Directory.GetFiles(Path.GetDirectoryName(_tempFilePath)!, Path.GetFileName(_tempFilePath) + ".corrupt-*");
        Assert.Single(corruptCopies);
        Assert.Equal("{ \"Hosts\": [ broken", await File.ReadAllTextAsync(corruptCopies[0]));
    }

    [Fact]
    public async Task Save_KeepsPreviousVersionInBackupAndLeavesNoTempFile()
    {
        await _repository.SaveAsync(new HostProfile { Name = "First", Host = "10.0.0.1" });
        string firstContent = await File.ReadAllTextAsync(_tempFilePath);

        await _repository.SaveAsync(new HostProfile { Name = "Second", Host = "10.0.0.2" });

        Assert.Equal(firstContent, await File.ReadAllTextAsync(_tempFilePath + ".bak"));
        Assert.False(File.Exists(_tempFilePath + ".tmp"));
    }

    [Fact]
    public async Task UpdateLayoutAsync_MovesHostAndReordersGroupMembers()
    {
        var groupA = new HostGroup { Name = "A" };
        var groupB = new HostGroup { Name = "B" };
        await _repository.SaveGroupAsync(groupA);
        await _repository.SaveGroupAsync(groupB);

        var h1 = new HostProfile { Name = "H1", GroupId = groupA.Id, Group = "A" };
        var h2 = new HostProfile { Name = "H2", GroupId = groupB.Id, Group = "B" };
        await _repository.SaveAsync(h1);
        await _repository.SaveAsync(h2);

        // Drop H1 above H2 in group B
        await _repository.UpdateLayoutAsync(
            Array.Empty<LayoutEntry>(),
            new[] { new LayoutEntry(h1.Id, groupB.Id, 0), new LayoutEntry(h2.Id, groupB.Id, 1) });

        var hosts = await _repository.GetAllAsync();
        var moved = hosts.Single(h => h.Id == h1.Id);
        Assert.Equal(groupB.Id, moved.GroupId);
        Assert.Equal("B", moved.Group);
        Assert.Equal(0, moved.Order);
        Assert.Equal(1, hosts.Single(h => h.Id == h2.Id).Order);
    }

    [Fact]
    public async Task UpdateLayoutAsync_GroupIntoOwnDescendant_ThrowsAndKeepsFileUnchanged()
    {
        var parent = new HostGroup { Name = "Parent" };
        var child = new HostGroup { Name = "Child", ParentId = parent.Id };
        await _repository.SaveGroupAsync(parent);
        await _repository.SaveGroupAsync(child);
        string before = await File.ReadAllTextAsync(_tempFilePath);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.UpdateLayoutAsync(
            new[] { new LayoutEntry(parent.Id, child.Id, 0) },
            Array.Empty<LayoutEntry>()));

        Assert.Equal(before, await File.ReadAllTextAsync(_tempFilePath));
    }

    [Fact]
    public async Task UpdatePasswordAsync_ChangesOnlyThePassword()
    {
        var group = new HostGroup { Name = "B" };
        await _repository.SaveGroupAsync(group);
        var host = new HostProfile { Name = "H", Host = "10.0.0.1", EncryptedPassword = "old" };
        await _repository.SaveAsync(host);

        // Moved meanwhile (e.g. by drag-and-drop); a stale copy must not undo that
        await _repository.UpdateLayoutAsync(Array.Empty<LayoutEntry>(), new[] { new LayoutEntry(host.Id, group.Id, 3) });
        await _repository.UpdatePasswordAsync(host.Id, "new");

        var stored = await _repository.GetByIdAsync(host.Id);
        Assert.NotNull(stored);
        Assert.Equal("new", stored!.EncryptedPassword);
        Assert.Equal(group.Id, stored.GroupId);
        Assert.Equal(3, stored.Order);
    }

    [Fact]
    public async Task UpdateAgentFingerprintAsync_ChangesOnlyTheFingerprint()
    {
        var host = new HostProfile { Name = "H", Host = "10.0.0.1", EncryptedPassword = "pw", Mode = ConnectionMode.Live, AgentPort = 50000 };
        await _repository.SaveAsync(host);

        await _repository.UpdateAgentFingerprintAsync(host.Id, "ABCD");
        var stored = await _repository.GetByIdAsync(host.Id);
        Assert.Equal("ABCD", stored!.AgentCertFingerprint);
        Assert.Equal(("pw", ConnectionMode.Live, 50000), (stored.EncryptedPassword, stored.Mode, stored.AgentPort));

        await _repository.UpdateAgentFingerprintAsync(host.Id, null);
        Assert.Null((await _repository.GetByIdAsync(host.Id))!.AgentCertFingerprint);
    }

    [Fact]
    public async Task LiveSettings_SurviveAReloadAndAnEditThatDoesNotCarryThem()
    {
        var host = new HostProfile { Name = "H", Host = "10.0.0.1", EncryptedPassword = "pw", Mode = ConnectionMode.Live };
        await _repository.SaveAsync(host);

        await _repository.UpdateLiveSettingsAsync(host.Id, new LiveSettings { ViewOnly = true, Quality = 2, UseJpeg = true, AudioEnabled = false, ActualSize = true, MonitorIndex = 1 });

        // the host edit dialog builds a new profile without Live
        await _repository.SaveAsync(new HostProfile { Id = host.Id, Name = "Renamed", Host = "10.0.0.1", EncryptedPassword = "pw", Mode = ConnectionMode.Live });

        var reloaded = await new HostProfileRepository(_tempFilePath).GetByIdAsync(host.Id);
        Assert.Equal("Renamed", reloaded!.Name);
        var live = reloaded.Live;
        Assert.NotNull(live);
        Assert.Equal((true, 2, true, false, true, (int?)1), (live!.ViewOnly, live.Quality, live.UseJpeg, live.AudioEnabled, live.ActualSize, live.MonitorIndex));
    }

    [Fact]
    public async Task UpdateLiveSettingsAsync_ChangesOnlyTheLiveSettings()
    {
        var host = new HostProfile { Name = "H", Host = "10.0.0.1", EncryptedPassword = "pw", Mode = ConnectionMode.Live, AgentCertFingerprint = "AB" };
        await _repository.SaveAsync(host);

        await _repository.UpdateLiveSettingsAsync(host.Id, new LiveSettings { ViewOnly = true });
        await _repository.UpdateLiveSettingsAsync(host.Id, new LiveSettings { ViewOnly = false, Quality = 0 });

        var stored = await _repository.GetByIdAsync(host.Id);
        Assert.Equal(("pw", "AB", "H"), (stored!.EncryptedPassword, stored.AgentCertFingerprint, stored.Name));
        Assert.Equal((false, 0), (stored.Live!.ViewOnly, stored.Live.Quality));
    }

    [Fact]
    public async Task LegacyFileWithoutLiveFields_LoadsAsRdpWithDefaultAgentPort()
    {
        var id = Guid.NewGuid();
        File.WriteAllText(_tempFilePath, "{\"Hosts\":[{\"Id\":\"" + id + "\",\"Name\":\"Old\",\"Host\":\"10.0.0.9\"}],\"Groups\":[]}");

        var stored = await _repository.GetByIdAsync(id);
        Assert.NotNull(stored);
        Assert.Equal(ConnectionMode.Rdp, stored!.Mode);
        Assert.Equal(HostProfile.DefaultAgentPort, stored.AgentPort);
        Assert.Null(stored.AgentCertFingerprint);
    }

    [Fact]
    public async Task LockedFile_ThrowsInsteadOfReturningEmptyStore()
    {
        await _repository.SaveAsync(new HostProfile { Name = "Locked", Host = "10.0.0.1" });

        using (new FileStream(_tempFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() => _repository.GetAllAsync());
        }

        var hosts = await _repository.GetAllAsync();
        Assert.Contains(hosts, h => h.Name == "Locked");
    }

    [Fact]
    public async Task EmptyFile_LoadsBackup_AndTheNextSaveKeepsTheBackup()
    {
        await _repository.SaveAsync(new HostProfile { Name = "Keep", Host = "10.0.0.1" });
        await _repository.SaveAsync(new HostProfile { Name = "Keep2", Host = "10.0.0.2" }); // .bak now holds "Keep"
        await File.WriteAllTextAsync(_tempFilePath, ""); // power loss left an empty file

        var hosts = await _repository.GetAllAsync();
        Assert.Contains(hosts, h => h.Name == "Keep");

        await _repository.SaveAsync(new HostProfile { Name = "New", Host = "10.0.0.3" });
        var after = await _repository.GetAllAsync();
        Assert.Contains(after, h => h.Name == "Keep");
        Assert.Contains(after, h => h.Name == "New");
        Assert.Contains("Keep", await File.ReadAllTextAsync(_tempFilePath + ".bak")); // not replaced by the empty file
    }

    [Fact]
    public async Task SaveAsync_WithOlderCopyMissingTheFingerprint_KeepsThePinnedOne()
    {
        var host = new HostProfile { Name = "H", Host = "10.0.0.1", Mode = ConnectionMode.Live };
        await _repository.SaveAsync(host);
        var staleCopy = new HostProfile { Id = host.Id, Name = "H2", Host = "10.0.0.1", Mode = ConnectionMode.Live };
        await _repository.UpdateAgentFingerprintAsync(host.Id, "AB"); // pinned on first connect

        await _repository.SaveAsync(staleCopy);

        var stored = await _repository.GetByIdAsync(host.Id);
        Assert.Equal(("H2", "AB"), (stored!.Name, stored.AgentCertFingerprint));
    }

    [Fact]
    public async Task SaveThenExplicitReset_ClearsThePinnedFingerprint()
    {
        var host = new HostProfile { Name = "H", Host = "10.0.0.1", Mode = ConnectionMode.Live, AgentCertFingerprint = "AB" };
        await _repository.SaveAsync(host);

        // what the host dialog's reset does: save without a pin, then clear it explicitly
        await _repository.SaveAsync(new HostProfile { Id = host.Id, Name = "H", Host = "10.0.0.1", Mode = ConnectionMode.Live });
        await _repository.UpdateAgentFingerprintAsync(host.Id, null);

        Assert.Null((await _repository.GetByIdAsync(host.Id))!.AgentCertFingerprint);
    }
}
