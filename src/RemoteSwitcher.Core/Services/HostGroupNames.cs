using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Services;

/// <summary>
/// The name of the group a host is in now. <see cref="HostProfile.Group"/> is a legacy copy of the name that stays
/// behind when the group is renamed or removed.
/// </summary>
public static class HostGroupNames
{
    /// <summary>Name shown for hosts outside every group.</summary>
    public const string Root = "기본";

    public static string Of(HostProfile host, IEnumerable<HostGroup> groups) =>
        groups.FirstOrDefault(g => g.Id == host.GroupId)?.Name ?? Root;
}
