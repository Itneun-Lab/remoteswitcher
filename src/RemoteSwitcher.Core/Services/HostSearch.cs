using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Services;

/// <summary>What the sidebar search looks at.</summary>
public static class HostSearch
{
    /// <param name="shownAddress">The address as the list shows it (with the port or live tag).</param>
    /// <param name="groupName">The group the host is in now, see <see cref="HostGroupNames.Of"/>.</param>
    public static bool Matches(HostProfile host, string shownAddress, string groupName, string term)
    {
        // Null-tolerant: a hand-edited hosts.json can hold "Notes": null
        bool Has(string? text) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;

        return Has(host.Name) || Has(shownAddress) || Has(groupName) || Has(host.Notes);
    }
}
