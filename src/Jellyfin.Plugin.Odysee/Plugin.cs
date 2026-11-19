// PROTOTYPE phase 0
using System;
using System.Security.Cryptography;
using Jellyfin.Plugin.Odysee.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Point d'entrée du plugin Odysee.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Chemins de l'application.</param>
    /// <param name="xmlSerializer">Sérialiseur XML.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        EnsureSecret();
    }

    /// <summary>
    /// Gets l'instance courante (null hors serveur, par exemple dans les tests).
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => OdyseeConstants.ChannelName;

    /// <inheritdoc />
    public override Guid Id => Guid.Parse(OdyseeConstants.PluginGuid);

    /// <inheritdoc />
    public override string Description => "Prototype phase 0 : vidéos gratuites d'Odysee, lecture directe MP4 sans transcodage.";

    /// <inheritdoc />
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration is PluginConfiguration incoming)
        {
            var current = Configuration;
            // La révision ne recule jamais (un POST qui l'omet la remettrait à 0).
            incoming.MediaSourceRevision = Math.Max(current.MediaSourceRevision, incoming.MediaSourceRevision);
            if (!string.Equals(current.AssumedVideoCodec, incoming.AssumedVideoCodec, StringComparison.Ordinal)
                || !string.Equals(current.AssumedAudioCodec, incoming.AssumedAudioCodec, StringComparison.Ordinal))
            {
                incoming.MediaSourceRevision++;
            }

            if (string.IsNullOrEmpty(incoming.PlayTokenSecret))
            {
                incoming.PlayTokenSecret = current.PlayTokenSecret;
            }
        }

        base.UpdateConfiguration(configuration);
    }

    private void EnsureSecret()
    {
        if (string.IsNullOrEmpty(Configuration.PlayTokenSecret))
        {
            Configuration.PlayTokenSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            SaveConfiguration();
        }
    }
}
