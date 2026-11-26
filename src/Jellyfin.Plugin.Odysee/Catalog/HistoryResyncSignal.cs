using System;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Asks <see cref="HistoryPlaylistService"/> to resynchronize the history playlist of a slot after its stored videos
/// changed without any host event. Odysee videos are channel items: <c>ILibraryManager.ItemAdded</c> and
/// <c>ItemUpdated</c> skip every item whose <c>SourceType</c> is not <c>Library</c> (<c>LibraryManager.cs</c> L2504-2512
/// and L2733-2741, v12.4), so a video recreated under "Kept" raises nothing (container validation, O2).
/// </summary>
public sealed class HistoryResyncSignal
{
    /// <summary>Raised with the slot whose videos changed.</summary>
    public event EventHandler<HistoryResyncEventArgs>? Requested;

    /// <summary>
    /// Requests a resynchronization of a slot (never throws: the handlers only schedule a debounced task).
    /// </summary>
    /// <param name="slot">Slot.</param>
    public void Request(int slot) => Requested?.Invoke(this, new HistoryResyncEventArgs(slot));
}

/// <summary>Slot of a <see cref="HistoryResyncSignal"/> request.</summary>
public sealed class HistoryResyncEventArgs : EventArgs
{
    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryResyncEventArgs"/> class.
    /// </summary>
    /// <param name="slot">Slot.</param>
    public HistoryResyncEventArgs(int slot) => Slot = slot;

    /// <summary>Gets the slot whose videos changed.</summary>
    public int Slot { get; }
}
