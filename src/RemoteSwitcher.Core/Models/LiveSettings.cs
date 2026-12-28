namespace RemoteSwitcher.Core.Models;

/// <summary>
/// What the user last chose in a host's live tab toolbar; restored on the next connection, also after a
/// restart. Changed only by the live tab (<see cref="Repositories.IHostProfileRepository.UpdateLiveSettingsAsync"/>).
/// </summary>
public class LiveSettings
{
    /// <summary>Read mode: watch only, nothing is sent to the remote PC.</summary>
    public bool ViewOnly { get; set; }

    /// <summary>0 high, 1 normal, 2 low (the protocol's QualityPreset).</summary>
    public int Quality { get; set; } = 1;

    /// <summary>JPEG instead of H.264.</summary>
    public bool UseJpeg { get; set; }

    public bool AudioEnabled { get; set; } = true;

    /// <summary>1:1 pixels instead of fitting the window.</summary>
    public bool ActualSize { get; set; }

    /// <summary>The remote monitor last chosen; null = the agent's default.</summary>
    public int? MonitorIndex { get; set; }

    public LiveSettings Clone() => (LiveSettings)MemberwiseClone();
}
