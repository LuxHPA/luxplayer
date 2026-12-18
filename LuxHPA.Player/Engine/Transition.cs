// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using System.Diagnostics;

namespace LuxHPA.Player.Engine;

/// <summary>
/// PCM gain arithmetic: the user volume as per-channel coefficients, applied to the frames copied into staging. Packing into device formats lives in <see cref="PcmPacker"/>.
/// </summary>
internal static class PcmGain
{
    #region Constants

    /// <summary>
    /// Largest magnitude of a coefficient-sample product before the shift
    /// </summary>
    private const long MaxProduct = 0x7fffffffffff;

    #endregion

    #region Public methods

    /// <summary>
    /// Per-channel gain for one batch: the user volume in software mode, unity otherwise
    /// </summary>
    public static PcmGainSnapshot Compose(PcmControls controls, VolumeMode mode) =>
        mode == VolumeMode.Software
            ? new PcmGainSnapshot(controls.UserLeft.Raw, controls.UserRight.Raw)
            : PcmGainSnapshot.Unity;

    /// <summary>
    /// Copies one span into staging, applying the gain
    /// </summary>
    public static void RenderPcm(PcmFrameView source, Span<CanonicalPcmFrame> destination, PcmGainSnapshot gain)
    {
        Debug.Assert(source.Length == destination.Length);
        if (gain == PcmGainSnapshot.Unity)
        {
            for (int index = 0; index < destination.Length; index++)
                destination[index] = source.Frame(index);
        }
        else
        {
            for (int index = 0; index < destination.Length; index++)
            {
                CanonicalPcmFrame input = source.Frame(index);
                destination[index] = new CanonicalPcmFrame(Scale(gain.Left, input.Left), Scale(gain.Right, input.Right));
            }
        }
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Clamps the product, then shifts it right by 16. Coefficients are <see cref="int"/> values, so the product
    /// fits in <see cref="long"/>.
    /// </summary>
    private static int Scale(long coefficient, int sample) =>
        (int)(Math.Clamp(coefficient * sample, -MaxProduct, MaxProduct) >> 16);

    #endregion
}
