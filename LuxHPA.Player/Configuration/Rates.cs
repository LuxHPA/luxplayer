// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// The sample rates the player declares: the standard rates up to a highest one, or a list
/// </summary>
internal static class Rates
{
    #region Internal methods

    /// <summary>
    /// The standard rates of the output library up to <paramref name="max"/>, with <paramref name="max"/> itself, which
    /// counts even when it is not a standard rate
    /// </summary>
    /// <param name="max">The highest rate, above zero</param>
    /// <returns>The rates in descending order</returns>
    internal static IReadOnlyList<uint> UpTo(uint max) =>
        NativeOutput.StandardRates.Where(rate => rate <= max).Append(max).Distinct().OrderDescending().ToArray();

    /// <summary>
    /// The rates of a list, each once
    /// </summary>
    /// <param name="rates">The rates, above zero</param>
    /// <returns>The rates in descending order</returns>
    internal static IReadOnlyList<uint> Of(IEnumerable<uint> rates) => rates.Distinct().OrderDescending().ToArray();

    #endregion
}
