using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Odysee.Admin;

/// <summary>Corps de la demande d'acceptation d'une nouvelle clé d'identité.</summary>
public sealed class IdentityResetRequest
{
    /// <summary>Gets or sets le texte de confirmation attendu : <see cref="AdminController.ResetConfirmation"/>.</summary>
    public string? Confirm { get; set; }
}

/// <summary>Corps de la demande de libération d'un emplacement de canal privé (aucune donnée d'utilisateur).</summary>
public sealed class SlotReleaseRequest
{
    /// <summary>Gets or sets l'index de l'emplacement, tel qu'affiché dans <c>Stats.PrivateChannels.AssignedSlots</c>.</summary>
    public int? Slot { get; set; }

    /// <summary>Gets or sets le texte de confirmation attendu : <see cref="AdminController.SlotReleaseConfirmation"/>.</summary>
    public string? Confirm { get; set; }
}

/// <summary>
/// Body of <c>POST Odysee/Admin/Users/Disabled</c> (v0.3.0): the complete set of users for whom the plugin is disabled.
/// </summary>
public sealed class DisabledUsersRequest
{
    /// <summary>Gets or sets the Ids of the users to disable (every other user is enabled).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "JSON request body.")]
    public List<Guid>? UserIds { get; set; }

    /// <summary>Gets or sets a value indicating whether the administrator confirms the purge of the private channels of
    /// newly disabled users (required as soon as one of them holds a channel).</summary>
    public bool ConfirmPurge { get; set; }
}

/// <summary>A Jellyfin user as seen by the Odysee administration (no data beyond what the Jellyfin dashboard shows).</summary>
/// <param name="Id">User Id.</param>
/// <param name="Name">User name.</param>
/// <param name="Disabled">The plugin is disabled for this user.</param>
/// <param name="HasChannel">The user holds a private Odysee channel slot.</param>
public sealed record OdyseeUserView(Guid Id, string Name, bool Disabled, bool HasChannel);

/// <summary>Occupation d'un cache.</summary>
/// <param name="Entries">Entrées.</param>
/// <param name="Bytes">Octets occupés (estimation pour la mémoire).</param>
/// <param name="MaxBytes">Limite.</param>
/// <param name="Hits">Succès.</param>
/// <param name="Misses">Défauts.</param>
/// <param name="Evictions">Évictions (cache disque seulement, sinon null).</param>
public sealed record CacheView(long Entries, long Bytes, long MaxBytes, long Hits, long Misses, long? Evictions);

/// <summary>Appels et temps de réponse d'une capacité Odysee.</summary>
/// <param name="Calls">Appels.</param>
/// <param name="Failures">Échecs.</param>
/// <param name="Samples">Mesures de temps de réponse retenues (1 h glissante).</param>
/// <param name="P50Milliseconds">Médiane (null si aucune mesure).</param>
/// <param name="P95Milliseconds">95e centile (null si aucune mesure).</param>
public sealed record CapabilityView(long Calls, long Failures, int Samples, double? P50Milliseconds, double? P95Milliseconds);

/// <summary>Refus de débit d'un utilisateur, identifié par son empreinte opaque.</summary>
/// <param name="Fingerprint">Empreinte de 8 caractères hexadécimaux (ni Id ni nom).</param>
/// <param name="Refusals">Nombre de refus.</param>
public sealed record RefusalView(string Fingerprint, long Refusals);

/// <summary>Statistiques pour la page d'administration. Aucune donnée personnelle ni secret.</summary>
/// <param name="Enabled">Interrupteur général.</param>
/// <param name="StartedAtUtc">Démarrage des compteurs (remis à zéro au redémarrage).</param>
/// <param name="IdentityAvailable">Clé d'identité chargée et cohérente.</param>
/// <param name="IdentityPending">Contrôles de la clé pas encore exécutés.</param>
/// <param name="IdentityReason">Raison de la désactivation (sans secret).</param>
/// <param name="DiskCache">Cache disque.</param>
/// <param name="MemoryCache">Cache mémoire.</param>
/// <param name="Counters">Compteurs.</param>
/// <param name="Capabilities">Appels Odysee par capacité.</param>
/// <param name="ActiveRelays">Relais actifs.</param>
/// <param name="BudgetFrozen">Budget gelé (429 d'Odysee).</param>
/// <param name="Refusals">Refus par empreinte d'utilisateur.</param>
/// <param name="PrivateChannels">Emplacements de canaux privés (aucun Id ni nom d'utilisateur).</param>
public sealed record StatsView(
    bool Enabled,
    DateTimeOffset StartedAtUtc,
    bool IdentityAvailable,
    bool IdentityPending,
    string? IdentityReason,
    CacheView DiskCache,
    CacheView MemoryCache,
    IReadOnlyDictionary<string, long> Counters,
    IReadOnlyDictionary<string, CapabilityView> Capabilities,
    int ActiveRelays,
    bool BudgetFrozen,
    IReadOnlyList<RefusalView> Refusals,
    PrivateChannelsView? PrivateChannels = null);

/// <summary>Emplacements de canaux privés (ADR-002 §9).</summary>
/// <param name="Capacity">Capacité configurée (nouvelles affectations).</param>
/// <param name="Registered">Canaux enregistrés (borne haute).</param>
/// <param name="Assigned">Emplacements affectés.</param>
/// <param name="Purging">Emplacements libérés en attente de purge.</param>
/// <param name="Available">Clé des emplacements chargée.</param>
/// <param name="AssignedSlots">Index des emplacements affectés (pour <c>POST Slots/Release</c>).</param>
public sealed record PrivateChannelsView(int Capacity, int Registered, int Assigned, int Purging, bool Available, IReadOnlyList<int>? AssignedSlots = null);

/// <summary>Une erreur API récente (déjà nettoyée à l'enregistrement).</summary>
/// <param name="TimestampUtc">Horodatage UTC.</param>
/// <param name="Capability">Capacité.</param>
/// <param name="Kind">Type.</param>
/// <param name="Operation">Opération symbolique.</param>
/// <param name="Message">Message nettoyé.</param>
public sealed record ErrorView(DateTimeOffset TimestampUtc, string Capability, string Kind, string Operation, string Message);

/// <summary>
/// API d'administration (ADR-006 §2). Toutes les routes exigent <c>RequiresElevation</c> (administrateur ou clé API
/// d'administration) : 401 sans jeton, 403 pour un utilisateur standard. Aucune réponse ne contient d'Id ni de nom
/// d'utilisateur, de jeton, de secret ou d'URL signée.
/// </summary>
[ApiController]
[Route("Odysee/Admin")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces("application/json")]
public sealed partial class AdminController : ControllerBase
{
    /// <summary>Texte exact à fournir pour confirmer l'acceptation d'une nouvelle clé d'identité.</summary>
    public const string ResetConfirmation = "ACCEPT_NEW_IDENTITY_KEY";

    /// <summary>Texte exact à fournir pour confirmer la libération d'un emplacement de canal privé.</summary>
    public const string SlotReleaseConfirmation = "RELEASE_PRIVATE_CHANNEL_SLOT";

    private readonly DiskCache _disk;
    private readonly BoundedMemoryCache _memory;
    private readonly PluginMetrics _metrics;
    private readonly RecentErrors _errors;
    private readonly RateLimiter _limiter;
    private readonly IIdentityKeyAdministration _identity;
    private readonly IOdyseeSettings _settings;
    private readonly IPrivateChannelStatus? _slots;
    private readonly IUserManager? _users;
    private readonly IPluginConfigurationAccessor? _configuration;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminController"/> class.
    /// </summary>
    /// <param name="disk">Cache disque.</param>
    /// <param name="memory">Cache mémoire.</param>
    /// <param name="metrics">Compteurs.</param>
    /// <param name="errors">Erreurs récentes.</param>
    /// <param name="limiter">Budget de lecture.</param>
    /// <param name="identity">Clé d'identité.</param>
    /// <param name="settings">Réglages.</param>
    /// <param name="slots">Emplacements des canaux privés.</param>
    /// <param name="users">Jellyfin users (user administration, v0.3.0).</param>
    /// <param name="configuration">Configuration (disabled users, v0.3.0).</param>
    public AdminController(
        DiskCache disk,
        BoundedMemoryCache memory,
        PluginMetrics metrics,
        RecentErrors errors,
        RateLimiter limiter,
        IIdentityKeyAdministration identity,
        IOdyseeSettings settings,
        IPrivateChannelStatus? slots = null,
        IUserManager? users = null,
        IPluginConfigurationAccessor? configuration = null)
    {
        _users = users;
        _configuration = configuration;
        _slots = slots;
        _disk = disk;
        _memory = memory;
        _metrics = metrics;
        _errors = errors;
        _limiter = limiter;
        _identity = identity;
        _settings = settings;
    }

    /// <summary>
    /// Statistiques (remises à zéro au redémarrage).
    /// </summary>
    /// <returns>Les statistiques.</returns>
    [HttpGet("Stats")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<StatsView> Stats()
    {
        Response.Headers.CacheControl = "no-store";
        _limiter.ReapExpiredRelays();
        var snapshot = _metrics.Snapshot();
        var disk = _disk.Stats();
        var memory = _memory.Stats();
        var identity = _identity.GetStatus();

        var counters = snapshot.Counters.ToDictionary(p => p.Key.ToString(), p => p.Value, StringComparer.Ordinal);
        var capabilities = new Dictionary<string, CapabilityView>(StringComparer.Ordinal);
        foreach (var capability in Enum.GetValues<OdyseeCapability>())
        {
            var latency = _metrics.Latency(capability);
            capabilities[capability.ToString()] = new CapabilityView(
                snapshot.Calls[capability],
                snapshot.Failures[capability],
                latency?.Count ?? 0,
                latency?.P50Milliseconds,
                latency?.P95Milliseconds);
        }

        // Défense en profondeur : seules les empreintes de la forme attendue sortent ; le reste est regroupé.
        var refusals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, count) in _limiter.RefusalsByUser())
        {
            var label = FingerprintRegex().IsMatch(key) ? key : "other";
            refusals[label] = refusals.GetValueOrDefault(label) + count;
        }

        return new StatsView(
            _settings.Enabled,
            snapshot.StartedAt,
            identity.Available,
            identity.Pending,
            identity.Reason,
            new CacheView(disk.Entries, disk.Bytes, disk.MaxBytes, disk.Hits, disk.Misses, disk.Evictions),
            new CacheView(memory.Entries, memory.EstimatedBytes, memory.MaxBytes, memory.Hits, memory.Misses, null),
            counters,
            capabilities,
            _limiter.ActiveRelays,
            _limiter.IsFrozen,
            refusals.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(20).Select(p => new RefusalView(p.Key, p.Value)).ToList(),
            PrivateChannels());
    }

    private PrivateChannelsView? PrivateChannels()
    {
        if (_slots is null)
        {
            return null;
        }

        var status = _slots.GetStatus();
        return new PrivateChannelsView(status.Capacity, status.Registered, status.Assigned, status.Purging, status.Available, status.AssignedSlots ?? Array.Empty<int>());
    }

    /// <summary>
    /// Dernières erreurs API (50 au plus, de la plus récente à la plus ancienne).
    /// </summary>
    /// <returns>Les erreurs, déjà nettoyées.</returns>
    [HttpGet("Errors")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ErrorView>> Errors()
    {
        Response.Headers.CacheControl = "no-store";
        return _errors.Snapshot()
            .Select(e => new ErrorView(e.TimestampUtc, e.Capability.ToString(), e.Kind, e.Operation, e.Message))
            .ToList();
    }

    /// <summary>
    /// Vide le cache disque et les caches mémoire du plugin.
    /// </summary>
    /// <returns>204.</returns>
    [HttpPost("Cache/Clear")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult ClearCache()
    {
        _disk.Clear();
        _memory.Clear();
        return NoContent();
    }

    /// <summary>
    /// Accepte une nouvelle clé d'identité (RS-M3). Exige <c>{"Confirm":"ACCEPT_NEW_IDENTITY_KEY"}</c> ; refusé (409)
    /// si la clé courante est saine ou si les contrôles n'ont pas pu s'exécuter. Les reprises Odysee de l'ancienne clé
    /// sont perdues ; l'ancien fichier de clé est conservé.
    /// </summary>
    /// <param name="request">Confirmation.</param>
    /// <returns>204, 400, 409 ou 500.</returns>
    [HttpPost("IdentityKey/Reset")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult ResetIdentityKey([FromBody] IdentityResetRequest? request)
    {
        if (request is null || !string.Equals(request.Confirm, ResetConfirmation, StringComparison.Ordinal))
        {
            return BadRequest("Confirmation required.");
        }

        return _identity.AcceptNewKey() switch
        {
            IdentityResetOutcome.Accepted => NoContent(),
            IdentityResetOutcome.NotNeeded => Conflict("The identity key is healthy: nothing to reset."),
            IdentityResetOutcome.NotReady => Conflict("The identity key checks have not run yet."),
            _ => StatusCode(StatusCodes.Status500InternalServerError, "The new key could not be written."),
        };
    }

    /// <summary>
    /// Libère un emplacement de canal privé (revue sécurité v0.2, M3) : <c>{"Slot":3,"Confirm":"RELEASE_PRIVATE_CHANNEL_SLOT"}</c>,
    /// l'index étant celui de <c>Stats.PrivateChannels.AssignedSlots</c>. L'emplacement passe en purge (éléments et registres
    /// supprimés au prochain passage de la maintenance) ; son occupant recevra un canal neuf à sa prochaine requête si
    /// un emplacement est libre.
    /// </summary>
    /// <param name="request">Emplacement et confirmation.</param>
    /// <returns>204, 400 ou 404.</returns>
    [HttpPost("Slots/Release")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult ReleaseSlot([FromBody] SlotReleaseRequest? request)
    {
        if (request is null || !string.Equals(request.Confirm, SlotReleaseConfirmation, StringComparison.Ordinal) || request.Slot is not { } slot)
        {
            return BadRequest("Confirmation required.");
        }

        if (_slots is null || !_slots.ReleaseSlot(slot))
        {
            return NotFound("No assigned private channel slot at this index.");
        }

        return NoContent();
    }

    /// <summary>
    /// Jellyfin users with their Odysee state (v0.3.0).
    /// </summary>
    /// <returns>The users, sorted by name.</returns>
    [HttpGet("Users")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<IReadOnlyList<OdyseeUserView>> Users()
    {
        Response.Headers.CacheControl = "no-store";
        if (_users is null || _configuration is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "User administration unavailable.");
        }

        return UserViews(_configuration.Current.DisabledUserIds ?? Array.Empty<Guid>());
    }

    /// <summary>
    /// Replaces the set of users for whom the plugin is disabled (v0.3.0). Strict validation: existing users only, at most
    /// <see cref="ConfigurationValidator.MaxDisabledUsers"/>; disabling a user who holds a private channel purges it
    /// (channel, history playlist, registries) and needs <see cref="DisabledUsersRequest.ConfirmPurge"/>. Re-enabled
    /// users get a new, empty channel at their next request.
    /// </summary>
    /// <param name="request">Complete set of disabled users and purge confirmation.</param>
    /// <returns>The users after the change.</returns>
    [HttpPost("Users/Disabled")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<IReadOnlyList<OdyseeUserView>> SetDisabledUsers([FromBody] DisabledUsersRequest? request)
    {
        Response.Headers.CacheControl = "no-store";
        if (_users is null || _configuration is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "User administration unavailable.");
        }

        if (request?.UserIds is not { } ids)
        {
            return BadRequest("UserIds required.");
        }

        var wanted = ids.Distinct().ToList();
        if (wanted.Count > ConfigurationValidator.MaxDisabledUsers)
        {
            return BadRequest("Too many users.");
        }

        var existing = _users.GetUsers().Select(u => u.Id).ToHashSet();
        if (wanted.Any(id => id == Guid.Empty || !existing.Contains(id)))
        {
            return BadRequest("Unknown user.");
        }

        var current = (_configuration.Current.DisabledUserIds ?? Array.Empty<Guid>()).ToHashSet();
        var added = wanted.Where(id => !current.Contains(id)).ToList();
        if (!request.ConfirmPurge && added.Any(id => _slots?.HasSlot(id) == true))
        {
            return BadRequest("Purge confirmation required: at least one user to disable has a private Odysee channel.");
        }

        // Saved first: from now on the disabled users have no usable slot (UserSlotStore.FindSlot). Then their slots are
        // released for purge (the maintenance also releases them if this step is interrupted). The release is logged with
        // the slot index only, never a user Id nor name.
        _configuration.SetDisabledUserIds(wanted);
        foreach (var id in added)
        {
            _slots?.ReleaseUser(id);
        }

        return UserViews(wanted);
    }

    private List<OdyseeUserView> UserViews(IReadOnlyCollection<Guid> disabled)
    {
        var set = disabled.ToHashSet();
        return _users!.GetUsers()
            .Select(u => new OdyseeUserView(u.Id, u.Username ?? string.Empty, set.Contains(u.Id), _slots?.HasSlot(u.Id) == true))
            .OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(u => u.Id)
            .ToList();
    }

    [GeneratedRegex(@"^[0-9a-f]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintRegex();
}
