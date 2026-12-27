// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// The end of PCM playback without a click: the frames copied into staging lose level down to silence, and the silence
/// goes on until the device holds nothing else. One for the process, as the output it plays on
/// </summary>
internal static class FadeOut
{
    #region Constants

    /// <summary>
    /// The fades in a second, so a fade lasts 50 ms
    /// </summary>
    private const uint PER_SECOND = 20;

    #endregion

    #region Static fields

    /// <summary>
    /// The frames that lose level
    /// </summary>
    private static ulong s_fading;

    /// <summary>
    /// The frames until the device holds only silence
    /// </summary>
    private static ulong s_total;

    /// <summary>
    /// The frames faded or silenced so far
    /// </summary>
    private static ulong s_applied;

    /// <summary>
    /// A fade was asked for
    /// </summary>
    private static bool s_asked;

    #endregion

    #region Public methods

    /// <summary>
    /// Asks for the fade of what the output is about to play
    /// </summary>
    /// <param name="rate">The frames the output plays in a second</param>
    /// <param name="bufferFrames">The frames the device queues</param>
    public static void Ask(uint rate, ulong bufferFrames)
    {
        s_fading = rate / PER_SECOND;
        s_total = s_fading + bufferFrames;
        Volatile.Write(ref s_applied, 0);
        Volatile.Write(ref s_asked, true);
    }

    /// <summary>
    /// Leaves the level alone again
    /// </summary>
    public static void Clear() => Volatile.Write(ref s_asked, false);

    /// <summary>
    /// Fades the frames of a batch, on the thread of the output
    /// </summary>
    /// <param name="frames">The frames, in the order they play</param>
    public static void Apply(Span<CanonicalPcmFrame> frames)
    {
        if (!Volatile.Read(ref s_asked))
            return;
        ulong applied = s_applied;
        for (int index = 0; index < frames.Length; index++, applied++)
        {
            long left = applied < s_fading ? (long)(s_fading - applied) : 0;
            CanonicalPcmFrame frame = frames[index];
            frames[index] = new CanonicalPcmFrame((int)(frame.Left * left / (long)s_fading), (int)(frame.Right * left / (long)s_fading));
        }
        Volatile.Write(ref s_applied, applied);
    }

    #endregion

    #region Properties

    /// <summary>
    /// The device holds only silence
    /// </summary>
    public static bool Silent => Volatile.Read(ref s_applied) >= s_total;

    #endregion
}
