using System;
using System.Linq;
using System.Threading;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Affectation d'un emplacement de canal privé (revue sécurité v0.2, M3) : un emplacement n'est affecté qu'à un
/// utilisateur qui existe (<see cref="IUserManager.GetUserById"/>), n'est pas désactivé, a accès au canal selon sa
/// politique de canaux, ET dont c'est la requête interactive en cours (principal de <see cref="IHttpContextAccessor"/>
/// égal à cet utilisateur). Jamais depuis une tâche de fond (« Actualiser les chaînes », balayage) ni pour un Guid
/// quelconque fourni par l'hôte : <c>HttpContext</c> se propage aux tâches lancées depuis une requête
/// (<c>AsyncLocal</c>), c'est donc l'égalité du principal qui compte, pas sa présence. Un utilisateur qui a déjà un
/// emplacement le garde.
/// </summary>
public sealed class SlotAssignment
{
    private readonly UserSlotStore _slots;
    private readonly PrivateChannelDirectory _directory;
    private readonly IHttpContextAccessor _http;
    private readonly Lazy<IUserManager> _users;

    /// <summary>
    /// Initializes a new instance of the <see cref="SlotAssignment"/> class.
    /// </summary>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="http">Requête en cours.</param>
    /// <param name="services">Conteneur (utilisateurs résolus à la demande : jamais de dépendance circulaire avec le
    /// gestionnaire de canaux qui construit les canaux).</param>
    public SlotAssignment(PrivateChannelDirectory directory, IHttpContextAccessor http, IServiceProvider services)
        : this(directory, http, new Lazy<IUserManager>(() => services.GetRequiredService<IUserManager>(), LazyThreadSafetyMode.ExecutionAndPublication))
    {
        ArgumentNullException.ThrowIfNull(services);
    }

    internal SlotAssignment(PrivateChannelDirectory directory, IHttpContextAccessor http, Lazy<IUserManager> users)
    {
        _directory = directory;
        _slots = directory.Slots;
        _http = http;
        _users = users;
    }

    /// <summary>
    /// Emplacement de l'utilisateur ; affecté seulement si toutes les conditions sont réunies.
    /// </summary>
    /// <param name="userId">Utilisateur.</param>
    /// <returns>L'emplacement, ou null (aucune affectation).</returns>
    public int? SlotFor(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            return null;
        }

        if (_slots.FindSlot(userId) is { } existing)
        {
            return existing;
        }

        if (!IsInteractiveRequestOf(userId)
            || _users.Value.GetUserById(userId) is not { } user
            || user.HasPermission(PermissionKind.IsDisabled))
        {
            return null;
        }

        return _slots.GetOrAssign(userId, slot => IsChannelAllowed(user, _directory.ChannelId(slot)));
    }

    /// <summary>
    /// Politique de canaux de l'utilisateur pour un canal, comme <c>Channel.IsVisible</c> de l'hôte (<c>Channel.cs</c>
    /// L28-42, v12.4, lu au spike S7, ADR-002 §9) : une liste <c>BlockedChannels</c> non vide remplace le contrôle
    /// « tous les canaux » / canaux autorisés. API : <c>UserEntityExtensions.HasPermission</c> / <c>GetPreferenceValues</c>
    /// (paquet Jellyfin.Data 12.4.0), <c>PermissionKind.EnableAllChannels</c>, <c>PreferenceKind.EnabledChannels</c>,
    /// <c>PreferenceKind.BlockedChannels</c> (Jellyfin.Database.Implementations 12.4.0).
    /// </summary>
    /// <param name="user">Utilisateur.</param>
    /// <param name="channelId">Canal.</param>
    /// <returns>Vrai si autorisé.</returns>
    internal static bool IsChannelAllowed(User user, Guid channelId)
    {
        if (channelId == Guid.Empty)
        {
            return false;
        }

        var blocked = user.GetPreferenceValues<Guid>(PreferenceKind.BlockedChannels);
        if (blocked.Length > 0)
        {
            return !blocked.Contains(channelId);
        }

        return user.HasPermission(PermissionKind.EnableAllChannels)
            || user.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).Contains(channelId);
    }

    private bool IsInteractiveRequestOf(Guid userId)
    {
        var raw = _http.HttpContext?.User?.FindFirst(OdyseeConstants.UserIdClaimType)?.Value;
        return Guid.TryParse(raw, out var principal) && principal == userId;
    }
}
