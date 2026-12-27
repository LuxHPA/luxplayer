// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Outputs;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// The devices the <see cref="DeviceService"/> lists and reads
/// </summary>
internal interface IDeviceReader
{
    /// <summary>
    /// The devices of every backend of this build
    /// </summary>
    /// <returns>The devices</returns>
    /// <exception cref="OutputException">The list does not read</exception>
    IReadOnlyList<Device> Devices();

    /// <summary>
    /// One read of the device of <paramref name="config"/>, which keeps nothing open
    /// </summary>
    /// <param name="config">The configuration</param>
    /// <param name="query">What the device takes, null on an error</param>
    /// <returns>The error, null when the device was read</returns>
    EndpointError? Query(AppConfig config, out DeviceQuery? query);
}

/// <summary>
/// The devices of the output library
/// </summary>
internal sealed class NativeDeviceReader : IDeviceReader
{
    #region Public methods

    /// <inheritdoc/>
    public IReadOnlyList<Device> Devices() => NativeOutput.Devices();

    /// <inheritdoc/>
    public EndpointError? Query(AppConfig config, out DeviceQuery? query) => Endpoints.QueryDevice(config, out query);

    #endregion
}
