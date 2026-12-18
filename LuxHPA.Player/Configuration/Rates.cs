// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Configuration;

/// <summary>
/// The sample rates of <c>-r</c>
/// </summary>
internal static class Rates
{
    #region Static fields

    /// <summary>
    /// The rates probed on a device, in descending order
    /// </summary>
    private static readonly uint[] s_candidates =
    [
        1536000, 1411200, 768000, 705600, 384000, 352800, 192000, 176400, 96000, 88200, 48000, 44100,
        32000, 24000, 22500, 16000, 12000, 11025, 8000,
    ];

    #endregion

    #region Internal methods

    /// <summary>
    /// Parses a maximum or a <c>min-max</c> range, both taken from the candidates, or a comma-separated list of at
    /// most 20 rates
    /// </summary>
    /// <param name="value">The rates of <c>-r</c>, without the delay</param>
    /// <returns>The rates in descending order</returns>
    /// <exception cref="PlayerException">A rate is not a positive decimal integer, or the list has more than 20
    /// rates</exception>
    internal static IReadOnlyList<uint> Parse(string value)
    {
        IEnumerable<uint> rates;
        if (value.Contains(','))
        {
            string[] list = value.Split(',');
            if (list.Length > 20)
                throw new PlayerException("-r takes at most 20 rates");
            rates = list.Select(ParseRate).ToArray();
        }
        else
        {
            int dash = value.IndexOf('-');
            uint min;
            uint max;
            if (dash < 0)
            {
                min = 1;
                max = ParseRate(value);
            }
            else
            {
                min = ParseRate(value.Substring(0, dash));
                max = ParseRate(value.Substring(dash + 1));
            }
            if (min > max)
            {
                uint swapped = min;
                min = max;
                max = swapped;
            }
            // The maximum given counts even when it is not a candidate
            rates = s_candidates.Where(rate => rate >= min && rate <= max).Append(max);
        }
        return rates.Distinct().OrderDescending().ToArray();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Parses one rate
    /// </summary>
    /// <param name="value">The rate as decimal digits</param>
    /// <returns>The rate, above zero</returns>
    /// <exception cref="PlayerException">The value is not a positive decimal integer</exception>
    private static uint ParseRate(string value) =>
        value.Length > 0 && value.All(char.IsAsciiDigit) && uint.TryParse(value, out uint rate) && rate > 0
            ? rate
            : throw new PlayerException("invalid sample rate");

    #endregion
}
