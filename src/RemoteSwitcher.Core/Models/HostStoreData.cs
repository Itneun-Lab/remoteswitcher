using System;
using System.Collections.Generic;

namespace RemoteSwitcher.Core.Models;

public class HostStoreData
{
    public int Version { get; set; } = 2;
    public string? KeyVerificationHash { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<HostGroup> Groups { get; set; } = new();
    public List<HostProfile> Hosts { get; set; } = new();
}
