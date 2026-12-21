// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Configuration;

/// <summary>
/// The sample rates the player declares: the standard rates up to a highest one, or a list
/// </summary>
internal static class Rates
{
    #region Static fields

    /// <summary>
    /// The standard rates, in descending order
    /// </summary>
    private static readonly uint[] s_candidates =
    [
        1536000, 1411200, 768000, 705600, 384000, 352800, 192000, 176400, 96000, 88200, 48000, 44100,
        32000, 24000, 22500, 16000, 12000, 11025, 8000,
    ];

    #endregion

    #region Internal methods

    /// <summary>
    /// The standard rates up to <paramref name="max"/>, with <paramref name="max"/> itself, which counts even when it
    /// is not a standard rate
    /// </summary>
    /// <param name="max">The highest rate, above zero</param>
    /// <returns>The rates in descending order</returns>
    internal static IReadOnlyList<uint> UpTo(uint max) =>
        s_candidates.Where(rate => rate <= max).Append(max).Distinct().OrderDescending().ToArray();

    /// <summary>
    /// The rates of a list, each once
    /// </summary>
    /// <param name="rates">The rates, above zero</param>
    /// <returns>The rates in descending order</returns>
    internal static IReadOnlyList<uint> Of(IEnumerable<uint> rates) => rates.Distinct().OrderDescending().ToArray();

    #endregion
}
