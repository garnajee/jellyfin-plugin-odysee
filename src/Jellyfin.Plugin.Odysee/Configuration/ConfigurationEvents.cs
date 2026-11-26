using System;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Notification of the configuration saved by the administrator (applies the settings live without the
/// layers depending on <c>Plugin</c>).
/// </summary>
public static class ConfigurationEvents
{
    /// <summary>Raised after every configuration save.</summary>
    public static event EventHandler? Applied;

    /// <summary>Raises <see cref="Applied"/>.</summary>
    public static void NotifyApplied() => Applied?.Invoke(null, EventArgs.Empty);
}
