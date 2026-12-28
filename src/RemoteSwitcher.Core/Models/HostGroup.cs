using System;

namespace RemoteSwitcher.Core.Models;

public class HostGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public Guid? ParentId { get; set; }
    public int Order { get; set; }
}
