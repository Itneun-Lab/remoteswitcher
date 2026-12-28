using System.Text.RegularExpressions;
using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Services;

/// <summary>The rules for making a new host out of an existing one.</summary>
public static class HostDuplication
{
    // One or more " (복사본)" / " (복사본 N)" at the end, after a name that is not empty
    private static readonly Regex CopySuffix = new(@"(?<=.)(?: \(복사본(?: [0-9]+)?\))+$", RegexOptions.Compiled);

    /// <summary>What the edit dialog opens with: every setting of the source under a new id and name.</summary>
    public static HostProfile CreateDraft(HostProfile source, IEnumerable<HostProfile> existingHosts)
    {
        var draft = source.Clone();
        draft.Id = Guid.NewGuid();
        draft.Name = CopyName(source.Name, existingHosts.Select(h => h.Name));
        draft.ConnectOnStartup = false; // or startup would connect to the same PC twice
        return draft;
    }

    /// <summary>
    /// "name (복사본)", or "(복사본 2)", "(복사본 3)"... when that is taken. A copy of a copy is numbered
    /// from the same base name instead of getting a second suffix.
    /// </summary>
    public static string CopyName(string sourceName, IEnumerable<string> existingNames)
    {
        var taken = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        var baseName = CopySuffix.Replace(sourceName, string.Empty);
        var name = $"{baseName} (복사본)";
        for (int number = 2; taken.Contains(name); number++)
        {
            name = $"{baseName} (복사본 {number})";
        }
        return name;
    }

    /// <summary>
    /// The profile to save, from what the dialog returned: the dialog carries no live settings,
    /// and the pinned certificate belongs to the source's remote tool only.
    /// </summary>
    public static HostProfile Finish(HostProfile source, HostProfile edited)
    {
        var result = edited.Clone();
        result.Live = source.Live?.Clone();
        if (!IsSameAgent(source, result)) result.AgentCertFingerprint = null;
        return result;
    }

    /// <summary>Whether both profiles reach the same remote tool: same computer and same tool port.</summary>
    public static bool IsSameAgent(HostProfile a, HostProfile b) =>
        a.AgentPort == b.AgentPort && string.Equals(Address(a.Host), Address(b.Host), StringComparison.OrdinalIgnoreCase);

    private static string Address(string host) =>
        HostAddress.TryNormalize(host, out var normalized, out _) ? normalized : host;

    /// <summary>
    /// New order values that put the copy right after its source. Empty when the two are not in
    /// the same group (another one was picked), so the copy stays at the end of its group.
    /// </summary>
    public static IReadOnlyList<LayoutEntry> LayoutAfter(HostStoreData store, Guid sourceId, Guid copyId)
    {
        var knownGroups = store.Groups.Select(g => g.Id).ToHashSet();
        // As in the tree: a host of a missing group is shown at the root
        Guid? ContainerOf(HostProfile h) => h.GroupId is { } id && knownGroups.Contains(id) ? id : null;

        var source = store.Hosts.FirstOrDefault(h => h.Id == sourceId);
        var copy = store.Hosts.FirstOrDefault(h => h.Id == copyId);
        if (source == null || copy == null || ContainerOf(source) != ContainerOf(copy)) return [];

        var container = ContainerOf(source);
        var siblings = store.Hosts
            .Where(h => h.Id != copyId && ContainerOf(h) == container)
            .OrderBy(h => h.Order)
            .ThenBy(h => h.Name)
            .ToList();
        siblings.Insert(siblings.IndexOf(source) + 1, copy);

        return siblings.Select((h, i) => new LayoutEntry(h.Id, container, i)).ToList();
    }
}
