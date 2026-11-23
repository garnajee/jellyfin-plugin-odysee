using System;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Notification de la configuration enregistrée par l'administrateur (applique les réglages à chaud sans que les
/// couches dépendent de <c>Plugin</c>).
/// </summary>
public static class ConfigurationEvents
{
    /// <summary>Levé après chaque enregistrement de la configuration.</summary>
    public static event EventHandler? Applied;

    /// <summary>Lève <see cref="Applied"/>.</summary>
    public static void NotifyApplied() => Applied?.Invoke(null, EventArgs.Empty);
}
