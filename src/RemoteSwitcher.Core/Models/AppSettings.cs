using System;
using System.Text.Json.Serialization;
using RemoteSwitcher.Core.Update;

namespace RemoteSwitcher.Core.Models;

public class AppSettings
{
    public bool IsSidebarOpenDefault { get; set; } = true;
    public bool DefaultSmartSizing { get; set; } = true;
    public bool AutoConnectOnStartup { get; set; } = true;
    
    private int _viewportMargin = 8;
    public int ViewportMargin
    {
        get => _viewportMargin;
        set => _viewportMargin = Math.Max(4, value); // Enforce minimum 4px margin
    }
    public string ViewportMarginColor { get; set; } = "#141416"; // Ink black default
    public double EdgeToggleVerticalRatio { get; set; } = 0.5; // 0.0 (top) ~ 1.0 (bottom), default center
    public bool AutoFitResolution { get; set; } = true;

    /// <summary>
    /// true: Windows key combinations (Win, Alt+Tab, Ctrl+Esc ...) go to the remote PC while the session has focus.
    /// false: they stay on this PC. Applied when a session connects.
    /// </summary>
    public bool SendWindowsKeysToRemote { get; set; } = true;

    public const double MinSidebarWidth = 150;
    public const double MaxSidebarWidth = 600;
    private double _sidebarWidth = 300;
    public double SidebarWidth
    {
        get => _sidebarWidth;
        set => _sidebarWidth = double.IsNaN(value) ? 300 : Math.Clamp(value, MinSidebarWidth, MaxSidebarWidth);
    }

    // Saved as text, so settings.json stays readable and the values do not depend on the order of the enum
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public UpdateMode UpdateMode { get; set; } = UpdateMode.Notify;
    public DateTimeOffset? LastUpdateCheck { get; set; }
    /// <summary>The version whose installation failed; automatic mode does not try that one again.</summary>
    public string? FailedUpdateVersion { get; set; }
}
