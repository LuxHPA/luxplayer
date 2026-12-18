// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Diagnostics;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// The audio frames of an epoch that came before its <c>Prepare</c> and were dropped: they are counted, and the count of
/// an epoch goes to the log in one line once the frames of another epoch come or the wait for them ends
/// </summary>
internal sealed class EarlyFrames
{
    #region Fields

    /// <summary>The epoch of the frames counted</summary>
    private ulong _epoch;

    /// <summary>The frames of <see cref="_epoch"/> dropped and not yet in the log</summary>
    private long _count;

    #endregion

    #region Public methods

    /// <summary>
    /// Counts a frame of <paramref name="epoch"/> dropped, after the count of the epoch before
    /// </summary>
    /// <param name="epoch">The epoch of the frame</param>
    public void Drop(ulong epoch)
    {
        if (epoch != this._epoch)
            this.Report();
        this._epoch = epoch;
        this._count++;
    }

    /// <summary>
    /// Writes the count of the frames dropped, when there are any
    /// </summary>
    public void Report()
    {
        if (this._count == 0)
            return;
        Log.Write(LogComponent.Middleware, LogLevel.Warn, $"{this._count} audio frames of epoch {this._epoch} before its Prepare dropped");
        this._count = 0;
    }

    #endregion
}
