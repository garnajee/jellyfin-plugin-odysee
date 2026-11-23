namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Accès injectable à la configuration courante (ADR-001 §3 : plus de <c>Plugin.Instance</c> dans le code métier).
/// </summary>
public interface IPluginConfigurationAccessor
{
    /// <summary>Gets la configuration courante (valeurs par défaut si le plugin n'est pas encore instancié).</summary>
    PluginConfiguration Current { get; }
}
