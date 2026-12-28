using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Repositories;

public interface IHostProfileRepository
{
    // Hosts
    Task<IReadOnlyList<HostProfile>> GetAllAsync();
    Task<HostProfile?> GetByIdAsync(Guid id);
    Task SaveAsync(HostProfile profile);
    Task DeleteAsync(Guid id);

    // Updates only the stored password, leaving every other field as it is in the file
    Task UpdatePasswordAsync(Guid id, string encryptedPassword);

    // Updates only the pinned agent certificate fingerprint (null clears it)
    Task UpdateAgentFingerprintAsync(Guid id, string? fingerprint);

    // Updates only the live tab settings (read mode, quality, ...). SaveAsync with Live == null keeps the stored ones
    Task UpdateLiveSettingsAsync(Guid id, LiveSettings settings);

    // Groups
    Task<IReadOnlyList<HostGroup>> GetAllGroupsAsync();
    Task<HostGroup?> GetGroupByIdAsync(Guid id);
    Task SaveGroupAsync(HostGroup group);
    Task DeleteGroupAsync(Guid id, bool deleteChildHostsAndGroups = false);

    // Drag-and-drop: apply new parent/order for the given groups and hosts in one save
    Task UpdateLayoutAsync(IReadOnlyList<LayoutEntry> groups, IReadOnlyList<LayoutEntry> hosts);

    // Bulk / Full Store
    Task<HostStoreData> GetStoreDataAsync();

    /// <summary>
    /// Set when a read found the file damaged; returned once, so the user is told once per damaged file.
    /// </summary>
    HostStoreRecovery? TakeRecoveryNotice() => null;

    Task SaveStoreDataAsync(HostStoreData data);
    Task MigratePasswordEncryptionAsync(RemoteSwitcher.Core.Security.ISecurityService oldSecService, RemoteSwitcher.Core.Security.ISecurityService newSecService);
}

