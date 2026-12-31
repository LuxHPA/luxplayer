// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.Outputs;

/// <summary>
/// The devices the player lists, reads and opens
/// </summary>
internal interface IOutputDevices
{
    /// <summary>
    /// The devices of every backend of this build
    /// </summary>
    /// <returns>The devices</returns>
    /// <exception cref="OutputException">The list does not read</exception>
    IReadOnlyList<Device> List();

    /// <summary>
    /// The device <paramref name="config"/> names; nothing is opened until it is read or opened
    /// </summary>
    /// <param name="config">The configuration of the device</param>
    /// <returns>The device</returns>
    IOutputDevice Device(OutputConfig config);
}

/// <summary>
/// The devices of the output library
/// </summary>
internal sealed class NativeDevices : IOutputDevices
{
    #region Public methods

    /// <inheritdoc/>
    public IReadOnlyList<Device> List() => NativeOutput.Devices();

    /// <inheritdoc/>
    public IOutputDevice Device(OutputConfig config) => new NativeDevice(config);

    #endregion
}
