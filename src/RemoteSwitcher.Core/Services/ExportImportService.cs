using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Security;

namespace RemoteSwitcher.Core.Services;

public class ExportImportService : IExportImportService
{
    private readonly IHostProfileRepository _repository;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public ExportImportService(IHostProfileRepository repository)
    {
        _repository = repository;
    }

    public async Task ExportAsync(string targetFilePath, string password, ISecurityService currentLocalSecurityService)
    {
        if (string.IsNullOrWhiteSpace(targetFilePath))
            throw new ArgumentException("내보낼 파일 경로를 지정해야 합니다.", nameof(targetFilePath));

        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("백업을 암호화할 마스터 비밀번호를 입력해야 합니다.", nameof(password));

        var storeData = await _repository.GetStoreDataAsync();
        var exportData = new HostStoreData
        {
            Version = storeData.Version,
            UpdatedAtUtc = DateTime.UtcNow,
            KeyVerificationHash = MasterKeySecurityService.GenerateVerificationHash(password)
        };

        var masterKeySecurity = new MasterKeySecurityService(password);

        // Copy groups
        foreach (var group in storeData.Groups)
        {
            exportData.Groups.Add(new HostGroup
            {
                Id = group.Id,
                Name = group.Name,
                ParentId = group.ParentId,
                Order = group.Order
            });
        }

        // Re-encrypt host passwords with MasterKey AES-GCM
        foreach (var host in storeData.Hosts)
        {
            // A clone, so that a setting added later is not left out of backups
            var exportHost = host.Clone();
            exportHost.EncryptedPassword = string.Empty; // only the re-encrypted one goes into the file

            if (!string.IsNullOrEmpty(host.EncryptedPassword))
            {
                try
                {
                    string plain = currentLocalSecurityService.Decrypt(host.EncryptedPassword);
                    if (!string.IsNullOrEmpty(plain))
                    {
                        exportHost.EncryptedPassword = masterKeySecurity.Encrypt(plain);
                    }
                }
                catch
                {
                    exportHost.EncryptedPassword = host.EncryptedPassword;
                }
            }

            exportData.Hosts.Add(exportHost);
        }

        string json = JsonSerializer.Serialize(exportData, JsonOptions);
        string? dir = Path.GetDirectoryName(targetFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        await File.WriteAllTextAsync(targetFilePath, json);
    }

    public async Task<ImportResult> ImportAsync(string sourceFilePath, string password, ISecurityService currentLocalSecurityService, bool replaceExisting = false)
    {
        if (!File.Exists(sourceFilePath))
            throw new FileNotFoundException("가져올 백업 파일을 찾을 수 없습니다.", sourceFilePath);

        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("백업 복호화 비밀번호를 입력해야 합니다.", nameof(password));

        string json = await File.ReadAllTextAsync(sourceFilePath);
        var importedData = ParseBackup(json);

        // Verify password if verification hash is present
        if (!string.IsNullOrEmpty(importedData.KeyVerificationHash))
        {
            bool valid = MasterKeySecurityService.VerifyPassword(password, importedData.KeyVerificationHash);
            if (!valid)
            {
                throw new UnauthorizedAccessException("마스터 비밀번호가 올바르지 않습니다.");
            }
        }

        // Replacing with nothing would only wipe the list
        if (replaceExisting && importedData.Hosts.Count == 0)
        {
            throw new InvalidOperationException("백업 파일에 호스트가 하나도 없어 전체 대체를 하지 않았습니다. 기존 호스트 목록은 그대로입니다.");
        }

        var masterKeySecurity = new MasterKeySecurityService(password);

        // Decrypt with MasterKey and re-encrypt with current local security (e.g. DPAPI)
        foreach (var host in importedData.Hosts)
        {
            if (!string.IsNullOrEmpty(host.EncryptedPassword))
            {
                try
                {
                    string plain = masterKeySecurity.Decrypt(host.EncryptedPassword);
                    if (!string.IsNullOrEmpty(plain))
                    {
                        host.EncryptedPassword = currentLocalSecurityService.Encrypt(plain);
                    }
                }
                catch
                {
                    // Keep as-is if already encrypted with local security or plain
                }
            }
        }

        if (replaceExisting)
        {
            // Passwords are now encrypted locally; the backup's verification hash would make the app
            // ask for a legacy master password on the next start
            importedData.KeyVerificationHash = null;
            importedData.UpdatedAtUtc = DateTime.UtcNow;
            await _repository.SaveStoreDataAsync(importedData);
            return new ImportResult(importedData.Hosts.Count, importedData.Groups.Count, true);
        }
        else
        {
            // Smart Merge
            var existingData = await _repository.GetStoreDataAsync();
            var groupDict = existingData.Groups.ToDictionary(g => g.Id);
            var hostDict = existingData.Hosts.ToDictionary(h => h.Id);

            foreach (var g in importedData.Groups)
            {
                if (!groupDict.ContainsKey(g.Id))
                {
                    existingData.Groups.Add(g);
                    groupDict[g.Id] = g;
                }
            }

            foreach (var h in importedData.Hosts)
            {
                if (hostDict.TryGetValue(h.Id, out var existingHost))
                {
                    int index = existingData.Hosts.IndexOf(existingHost);
                    if (index >= 0)
                    {
                        // A backup made before there were memos has none: merging it must not erase one
                        if (string.IsNullOrEmpty(h.Notes)) h.Notes = existingHost.Notes;
                        existingData.Hosts[index] = h;
                    }
                }
                else
                {
                    existingData.Hosts.Add(h);
                    hostDict[h.Id] = h;
                }
            }

            existingData.UpdatedAtUtc = DateTime.UtcNow;
            await _repository.SaveStoreDataAsync(existingData);
            return new ImportResult(importedData.Hosts.Count, importedData.Groups.Count, false);
        }
    }

    /// <summary>
    /// Any JSON object deserializes into an empty <see cref="HostStoreData"/>, so a file is only taken for a backup
    /// when it really has a host list.
    /// </summary>
    private static HostStoreData ParseBackup(string json)
    {
        const string notABackup = "RemoteSwitcher 백업 파일이 아니거나 형식이 올바르지 않습니다. 기존 호스트 목록은 바꾸지 않았습니다.";
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.EnumerateObject().Any(p => p.Name.Equals(nameof(HostStoreData.Hosts), StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(notABackup);
            }

            var data = JsonSerializer.Deserialize<HostStoreData>(json, JsonOptions);
            if (data?.Hosts is null || data.Groups is null || data.Hosts.Contains(null!) || data.Groups.Contains(null!))
            {
                throw new InvalidOperationException(notABackup);
            }

            return data;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(notABackup, ex);
        }
    }
}
