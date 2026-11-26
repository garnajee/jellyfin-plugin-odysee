using System;
using System.Collections.Generic;
using System.Threading;

namespace Jellyfin.Plugin.Odysee.Configuration;

/// <summary>
/// Fast membership test of <see cref="PluginConfiguration.DisabledUserIds"/> (v0.3.0): asked for every request and every
/// private channel, so the set is rebuilt only when the configured array changes (reference comparison). User Ids are
/// not secrets but are never logged.
/// </summary>
public sealed class DisabledUsers
{
    private readonly Func<IReadOnlyList<Guid>?> _source;
    private Snapshot _snapshot = new(null, new HashSet<Guid>());

    /// <summary>
    /// Initializes a new instance of the <see cref="DisabledUsers"/> class.
    /// </summary>
    /// <param name="source">Current configured Ids.</param>
    internal DisabledUsers(Func<IReadOnlyList<Guid>?> source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DisabledUsers"/> class from the plugin configuration.
    /// </summary>
    /// <param name="configuration">Configuration.</param>
    public DisabledUsers(IPluginConfigurationAccessor configuration)
        : this(() => configuration.Current.DisabledUserIds)
    {
        ArgumentNullException.ThrowIfNull(configuration);
    }

    /// <summary>
    /// Indicates whether the plugin is disabled for a user.
    /// </summary>
    /// <param name="userId">User.</param>
    /// <returns>True if disabled.</returns>
    public bool Contains(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            return false;
        }

        var source = _source();
        var snapshot = Volatile.Read(ref _snapshot);
        if (!ReferenceEquals(snapshot.Source, source))
        {
            snapshot = new Snapshot(source, source is null ? new HashSet<Guid>() : new HashSet<Guid>(source));
            Volatile.Write(ref _snapshot, snapshot);
        }

        return snapshot.Set.Contains(userId);
    }

    private sealed record Snapshot(IReadOnlyList<Guid>? Source, HashSet<Guid> Set);
}
