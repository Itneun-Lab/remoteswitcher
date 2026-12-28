using System;

namespace RemoteSwitcher.Core.Models;

/// <summary>
/// New position of a group or host after a drag-and-drop move.
/// For a group, <see cref="ParentId"/> is its parent group; for a host, it is the group it belongs to.
/// </summary>
public record LayoutEntry(Guid Id, Guid? ParentId, int Order);
