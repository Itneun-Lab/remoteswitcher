using System;
using System.IO;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Security;
using RemoteSwitcher.Core.Services;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Services;

public class ExportImportServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _storeFile;
    private readonly string _exportFile;
    private readonly HostProfileRepository _repository;
    private readonly ExportImportService _service;
    private readonly MasterKeySecurityService _localSecService;

    public ExportImportServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RemoteSwitcher_ExportTests_" + Guid.NewGuid());
        Directory.CreateDirectory(_tempDir);
        _storeFile = Path.Combine(_tempDir, "hosts.json");
        _exportFile = Path.Combine(_tempDir, "backup.rsbackup");
        _repository = new HostProfileRepository(_storeFile);
        _service = new ExportImportService(_repository);
        _localSecService = new MasterKeySecurityService("local-password-123");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task ExportAndImport_Roundtrip_ShouldPreserveDataAndDecryptCorrectly()
    {
        // Arrange
        var group = new HostGroup { Id = Guid.NewGuid(), Name = "서버그룹" };
        var host = new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "웹서버",
            Host = "192.168.1.100",
            Port = 3389,
            Username = "admin",
            EncryptedPassword = _localSecService.Encrypt("SuperSecretP@ss1"),
            GroupId = group.Id,
            Group = group.Name,
            Mode = ConnectionMode.Live,
            AgentPort = 50001,
            AgentCertFingerprint = "FP"
        };

        var store = new HostStoreData();
        store.Groups.Add(group);
        store.Hosts.Add(host);
        await _repository.SaveStoreDataAsync(store);

        // Act - Export with backup password
        string backupPassword = "BackupMasterPassword!#";
        await _service.ExportAsync(_exportFile, backupPassword, _localSecService);

        // Assert export file exists
        Assert.True(File.Exists(_exportFile));

        // Clear repository to test import
        await _repository.SaveStoreDataAsync(new HostStoreData());

        // Act - Import into clean repository
        var result = await _service.ImportAsync(_exportFile, backupPassword, _localSecService, replaceExisting: true);

        // Assert
        Assert.Equal(1, result.ImportedHostsCount);
        Assert.Equal(1, result.ImportedGroupsCount);

        var restoredStore = await _repository.GetStoreDataAsync();
        // Otherwise the next start would ask for a legacy master password
        Assert.Null(restoredStore.KeyVerificationHash);
        Assert.Single(restoredStore.Hosts);
        Assert.Equal("웹서버", restoredStore.Hosts[0].Name);
        Assert.Equal((ConnectionMode.Live, 50001, "FP"), (restoredStore.Hosts[0].Mode, restoredStore.Hosts[0].AgentPort, restoredStore.Hosts[0].AgentCertFingerprint));
        Assert.Equal("SuperSecretP@ss1", _localSecService.Decrypt(restoredStore.Hosts[0].EncryptedPassword));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{ \"name\": \"package\", \"version\": \"1.0\" }")]
    [InlineData("{ \"Hosts\": null }")]
    [InlineData("{ \"Hosts\": \"none\" }")]
    [InlineData("{ \"Hosts\": [ null ] }")]
    [InlineData("{ \"Hosts\": [], \"Groups\": null }")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("not json at all")]
    [InlineData("")]
    public async Task Import_FileThatIsNotABackup_IsRefusedAndKeepsTheHosts(string content)
    {
        await _repository.SaveAsync(new HostProfile { Name = "Keep", Host = "10.0.0.1" });
        await File.WriteAllTextAsync(_exportFile, content);

        foreach (bool replace in new[] { true, false })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => _service.ImportAsync(_exportFile, "AnyPassword", _localSecService, replace));
        }

        Assert.Equal("Keep", Assert.Single(await _repository.GetAllAsync()).Name);
    }

    [Fact]
    public async Task Import_ReplaceWithABackupWithoutHosts_IsRefusedAndKeepsTheHosts()
    {
        await _service.ExportAsync(_exportFile, "BackupPassword", _localSecService); // no hosts yet
        await _repository.SaveAsync(new HostProfile { Name = "Keep", Host = "10.0.0.1" });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ImportAsync(_exportFile, "BackupPassword", _localSecService, replaceExisting: true));

        Assert.Equal("Keep", Assert.Single(await _repository.GetAllAsync()).Name);
    }

    [Fact]
    public async Task Import_MergeABackupWithoutHosts_AddsItsGroups()
    {
        await _repository.SaveGroupAsync(new HostGroup { Name = "빈 그룹" });
        await _service.ExportAsync(_exportFile, "BackupPassword", _localSecService);
        await _repository.SaveStoreDataAsync(new HostStoreData());

        var result = await _service.ImportAsync(_exportFile, "BackupPassword", _localSecService);

        Assert.Equal((0, 1), (result.ImportedHostsCount, result.ImportedGroupsCount));
        Assert.Equal("빈 그룹", Assert.Single(await _repository.GetAllGroupsAsync()).Name);
    }

    [Fact]
    public async Task Import_PlainStoreFileWithLowerCasePropertyNames_IsStillAccepted()
    {
        await File.WriteAllTextAsync(_exportFile, "{ \"hosts\": [ { \"name\": \"A\", \"host\": \"10.0.0.2\" } ] }");

        var result = await _service.ImportAsync(_exportFile, "AnyPassword", _localSecService, replaceExisting: true);

        Assert.Equal(1, result.ImportedHostsCount);
        Assert.Equal("A", Assert.Single(await _repository.GetAllAsync()).Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExportAndImport_KeepsNotes(bool replaceExisting)
    {
        var host = new HostProfile { Name = "A", Host = "10.0.0.1", Notes = "첫 줄\r\n둘째 줄" };
        await _repository.SaveAsync(host);
        await _service.ExportAsync(_exportFile, "BackupPassword", _localSecService);
        await _repository.SaveStoreDataAsync(new HostStoreData());

        await _service.ImportAsync(_exportFile, "BackupPassword", _localSecService, replaceExisting);

        Assert.Equal("첫 줄\r\n둘째 줄", Assert.Single(await _repository.GetAllAsync()).Notes);
    }

    [Fact]
    public async Task Import_MergeABackupMadeBeforeMemos_KeepsTheMemoWrittenSince()
    {
        var id = Guid.NewGuid();
        await _repository.SaveAsync(new HostProfile { Id = id, Name = "Now", Host = "10.0.0.1", Notes = "메모" });
        await File.WriteAllTextAsync(_exportFile,
            $"{{ \"Hosts\": [ {{ \"Id\": \"{id}\", \"Name\": \"Then\", \"Host\": \"10.0.0.1\" }} ] }}");

        await _service.ImportAsync(_exportFile, "AnyPassword", _localSecService);

        var host = Assert.Single(await _repository.GetAllAsync());
        Assert.Equal(("Then", "메모"), (host.Name, host.Notes));
    }

    [Fact]
    public async Task Export_PasswordThisPcCannotRead_IsNotPutIntoTheBackup()
    {
        var dpapi = new DpapiSecurityService();
        await _repository.SaveAsync(new HostProfile { Name = "A", Host = "10.0.0.1", EncryptedPassword = "Zm9yZWlnbiBjaXBoZXIgdGV4dA==" });

        await _service.ExportAsync(_exportFile, "BackupPassword", dpapi);
        await _service.ImportAsync(_exportFile, "BackupPassword", _localSecService, replaceExisting: true);

        Assert.Equal(string.Empty, Assert.Single(await _repository.GetAllAsync()).EncryptedPassword);
    }

    [Fact]
    public async Task Import_WrongPassword_ShouldThrowUnauthorizedAccessException()
    {
        // Arrange
        var store = new HostStoreData();
        store.Hosts.Add(new HostProfile { Id = Guid.NewGuid(), Name = "DB서버" });
        await _repository.SaveStoreDataAsync(store);

        await _service.ExportAsync(_exportFile, "CorrectPassword123", _localSecService);

        // Act & Assert
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
        {
            await _service.ImportAsync(_exportFile, "WrongPassword", _localSecService);
        });
    }
}
