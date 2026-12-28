using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Repositories;

public class HostProfileRepository : IHostProfileRepository
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    // The file on disk was empty or damaged when last read: the next save must not rotate it into .bak,
    // or the last good backup would be replaced by the broken file
    private bool _keepBackup;
    // Every read of a damaged file recovers again until a save replaces it; this keeps the notice to one
    private string? _reportedDamage;
    private HostStoreRecovery? _recovery;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public HostProfileRepository(string? customFilePath = null)
    {
        if (string.IsNullOrEmpty(customFilePath))
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string appDir = Path.Combine(appData, "RemoteSwitcher");
            Directory.CreateDirectory(appDir);
            _filePath = Path.Combine(appDir, "hosts.json");
        }
        else
        {
            _filePath = customFilePath;
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
    }

    public HostStoreRecovery? TakeRecoveryNotice() => Interlocked.Exchange(ref _recovery, null);

    public async Task<HostStoreData> GetStoreDataAsync()
    {
        await _semaphore.WaitAsync();
        try
        {
            return await LoadStoreDataInternalAsync();
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task SaveStoreDataAsync(HostStoreData data)
    {
        await _semaphore.WaitAsync();
        try
        {
            await SaveStoreDataInternalAsync(data);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<IReadOnlyList<HostProfile>> GetAllAsync()
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            return data.Hosts;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<HostProfile?> GetByIdAsync(Guid id)
    {
        var list = await GetAllAsync();
        return list.FirstOrDefault(p => p.Id == id);
    }

    public async Task SaveAsync(HostProfile profile)
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            int index = data.Hosts.FindIndex(p => p.Id == profile.Id);
            if (index >= 0)
            {
                // The host edit dialog does not carry the live tab's settings: keep what the tab saved.
                // The same for a certificate pinned while the caller held an older copy (an explicit reset
                // goes through UpdateAgentFingerprintAsync).
                profile.Live ??= data.Hosts[index].Live;
                profile.AgentCertFingerprint ??= data.Hosts[index].AgentCertFingerprint;
                data.Hosts[index] = profile;
            }
            else
            {
                data.Hosts.Add(profile);
            }

            await SaveStoreDataInternalAsync(data);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task DeleteAsync(Guid id)
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            data.Hosts.RemoveAll(p => p.Id == id);
            await SaveStoreDataInternalAsync(data);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task UpdatePasswordAsync(Guid id, string encryptedPassword)
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            var host = data.Hosts.FirstOrDefault(h => h.Id == id);
            if (host == null) return;

            host.EncryptedPassword = encryptedPassword;
            await SaveStoreDataInternalAsync(data);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task UpdateAgentFingerprintAsync(Guid id, string? fingerprint)
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            var host = data.Hosts.FirstOrDefault(h => h.Id == id);
            if (host == null) return;

            host.AgentCertFingerprint = fingerprint;
            await SaveStoreDataInternalAsync(data);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task UpdateLiveSettingsAsync(Guid id, LiveSettings settings)
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            var host = data.Hosts.FirstOrDefault(h => h.Id == id);
            if (host == null) return;

            host.Live = settings.Clone();
            await SaveStoreDataInternalAsync(data);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<IReadOnlyList<HostGroup>> GetAllGroupsAsync()
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            return data.Groups;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<HostGroup?> GetGroupByIdAsync(Guid id)
    {
        var groups = await GetAllGroupsAsync();
        return groups.FirstOrDefault(g => g.Id == id);
    }

    public async Task SaveGroupAsync(HostGroup group)
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            int index = data.Groups.FindIndex(g => g.Id == group.Id);
            if (index >= 0)
            {
                data.Groups[index] = group;
            }
            else
            {
                data.Groups.Add(group);
            }

            await SaveStoreDataInternalAsync(data);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task DeleteGroupAsync(Guid id, bool deleteChildHostsAndGroups = false)
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            var targetGroup = data.Groups.FirstOrDefault(g => g.Id == id);
            if (targetGroup == null)
                return;

            // Collect all descendant group IDs recursively
            var allTargetGroupIds = new HashSet<Guid> { id };
            bool added;
            do
            {
                added = false;
                foreach (var g in data.Groups)
                {
                    if (g.ParentId.HasValue && allTargetGroupIds.Contains(g.ParentId.Value) && !allTargetGroupIds.Contains(g.Id))
                    {
                        allTargetGroupIds.Add(g.Id);
                        added = true;
                    }
                }
            } while (added);

            if (deleteChildHostsAndGroups)
            {
                // Delete all descendant groups and hosts in them
                data.Groups.RemoveAll(g => allTargetGroupIds.Contains(g.Id));
                data.Hosts.RemoveAll(h => h.GroupId.HasValue && allTargetGroupIds.Contains(h.GroupId.Value));
            }
            else
            {
                // Reparent sub-groups to target's parent, and set hosts' GroupId to target's parent (or null)
                var newParentId = targetGroup.ParentId;
                foreach (var g in data.Groups.Where(g => g.ParentId == id))
                {
                    g.ParentId = newParentId;
                }

                foreach (var h in data.Hosts.Where(h => h.GroupId == id))
                {
                    h.GroupId = newParentId;
                }

                data.Groups.RemoveAll(g => g.Id == id);
            }

            await SaveStoreDataInternalAsync(data);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task UpdateLayoutAsync(IReadOnlyList<LayoutEntry> groups, IReadOnlyList<LayoutEntry> hosts)
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();

            var groupById = new Dictionary<Guid, HostGroup>();
            foreach (var g in data.Groups)
            {
                groupById.TryAdd(g.Id, g);
            }

            foreach (var entry in groups)
            {
                if (entry.ParentId == entry.Id)
                    throw new InvalidOperationException("그룹을 자기 자신의 하위로 이동할 수 없습니다.");

                if (groupById.TryGetValue(entry.Id, out var group))
                {
                    group.ParentId = entry.ParentId;
                    group.Order = entry.Order;
                }
            }

            // Reject a move that would put a group inside its own descendant (it would vanish from the tree)
            foreach (var group in data.Groups)
            {
                var visited = new HashSet<Guid> { group.Id };
                for (var parentId = group.ParentId; parentId.HasValue && groupById.TryGetValue(parentId.Value, out var parent); parentId = parent.ParentId)
                {
                    if (!visited.Add(parent.Id))
                        throw new InvalidOperationException("그룹을 자신의 하위 그룹 안으로 이동할 수 없습니다.");
                }
            }

            foreach (var entry in hosts)
            {
                var host = data.Hosts.FirstOrDefault(h => h.Id == entry.Id);
                if (host == null) continue;

                host.GroupId = entry.ParentId;
                host.Order = entry.Order;
                // Keep the legacy group name in sync with the new group
                host.Group = entry.ParentId.HasValue && groupById.TryGetValue(entry.ParentId.Value, out var g) ? g.Name : "기본";
            }

            data.UpdatedAtUtc = DateTime.UtcNow;
            await SaveStoreDataInternalAsync(data);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<HostStoreData> LoadStoreDataInternalAsync()
    {
        if (!File.Exists(_filePath))
        {
            return new HostStoreData();
        }

        // IO failures (e.g. file locked) propagate: returning an empty store here would let the next save wipe the hosts
        string json = await SafeFile.ReadAllTextWithRetryAsync(_filePath);
        try
        {
            // An empty file (power loss mid-write) is as broken as a garbled one: the backup has the hosts
            if (string.IsNullOrWhiteSpace(json)) throw new JsonException("hosts file is empty");
            var parsed = await ParseStoreDataAsync(json);
            _keepBackup = false;
            _reportedDamage = null;
            return parsed;
        }
        catch (JsonException)
        {
            // Unparseable: keep the damaged file aside, then fall back to the last good backup
            _keepBackup = true;
            string? corruptCopy = string.IsNullOrWhiteSpace(json) ? null : SafeFile.PreserveCorruptCopy(_filePath);

            var restored = await LoadBackupAsync();

            if (_reportedDamage != json)
            {
                _reportedDamage = json;
                _recovery = new HostStoreRecovery(restored != null, corruptCopy);
            }

            return restored ?? new HostStoreData();
        }
    }

    /// <returns>The last good backup, or null when there is none that can be used.</returns>
    private async Task<HostStoreData?> LoadBackupAsync()
    {
        string backupPath = _filePath + ".bak";
        if (!File.Exists(backupPath)) return null;

        try
        {
            string backupJson = await SafeFile.ReadAllTextWithRetryAsync(backupPath);
            return string.IsNullOrWhiteSpace(backupJson) ? null : await ParseStoreDataAsync(backupJson);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Backup unusable too; the corrupt copy is preserved, start empty
            return null;
        }
    }

    private async Task<HostStoreData> ParseStoreDataAsync(string json)
    {
        // Check if json is v1 (starts with '[') or v2 (starts with '{')
        if (json.TrimStart().StartsWith('['))
        {
            // Legacy v1 list format: migrate to v2 and persist immediately
            var legacyHosts = JsonSerializer.Deserialize<List<HostProfile>>(json, JsonOptions) ?? new();
            var migrated = MigrateV1ToV2(legacyHosts);
            await SaveStoreDataInternalAsync(migrated);
            return migrated;
        }

        return JsonSerializer.Deserialize<HostStoreData>(json, JsonOptions) ?? new();
    }

    private async Task SaveStoreDataInternalAsync(HostStoreData data)
    {
        // Atomic replace; the previous version becomes the automatic .bak
        string json = JsonSerializer.Serialize(data, JsonOptions);
        await SafeFile.WriteAllTextAtomicAsync(_filePath, json, _keepBackup ? null : _filePath + ".bak");
        _keepBackup = false;
    }

    /// <summary>
    /// Migrates host passwords between different security services (e.g. DPAPI -> MasterKey AES-GCM or vice versa)
    /// without losing any existing host data.
    /// </summary>
    public async Task MigratePasswordEncryptionAsync(
        RemoteSwitcher.Core.Security.ISecurityService oldSecService,
        RemoteSwitcher.Core.Security.ISecurityService newSecService)
    {
        await _semaphore.WaitAsync();
        try
        {
            var data = await LoadStoreDataInternalAsync();
            bool modified = false;

            foreach (var host in data.Hosts)
            {
                if (string.IsNullOrEmpty(host.EncryptedPassword))
                    continue;

                try
                {
                    string plain = oldSecService.Decrypt(host.EncryptedPassword);
                    if (!string.IsNullOrEmpty(plain))
                    {
                        host.EncryptedPassword = newSecService.Encrypt(plain);
                        modified = true;
                    }
                }
                catch
                {
                    // If decryption fails, keep existing encrypted password intact
                }
            }

            if (modified)
            {
                data.UpdatedAtUtc = DateTime.UtcNow;
                await SaveStoreDataInternalAsync(data);
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private static HostStoreData MigrateV1ToV2(List<HostProfile> legacyHosts)
    {
        var storeData = new HostStoreData();
        var groupMap = new Dictionary<string, HostGroup>(StringComparer.OrdinalIgnoreCase);

        foreach (var host in legacyHosts)
        {
            string groupName = string.IsNullOrWhiteSpace(host.Group) ? "기본" : host.Group.Trim();
            if (!groupMap.TryGetValue(groupName, out var group))
            {
                group = new HostGroup
                {
                    Id = Guid.NewGuid(),
                    Name = groupName,
                    ParentId = null,
                    Order = groupMap.Count
                };
                groupMap[groupName] = group;
                storeData.Groups.Add(group);
            }

            host.GroupId = group.Id;
            storeData.Hosts.Add(host);
        }

        return storeData;
    }

}
