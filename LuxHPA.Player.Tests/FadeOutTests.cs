// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The fade is one for the process: its tests run apart from the others, which check the samples of the renderer
/// </summary>
[CollectionDefinition(nameof(FadeOutCollection), DisableParallelization = true)]
public sealed class FadeOutCollection;

/// <summary>
/// The fade of the PCM at the end of playback
/// </summary>
[Collection(nameof(FadeOutCollection))]
public sealed class FadeOutTests
{
    #region Public methods

    /// <summary>
    /// Across batches of any size the level goes down to zero in steps no larger than one frame of the fade, and the
    /// device holds only silence once it took the frames of its buffer after them
    /// </summary>
    [Fact]
    public void TheLevelGoesDownWithoutStepsAcrossBatchesAndThenTheDeviceFillsWithSilence()
    {
        const int Level = int.MinValue;
        const int Fading = 2_400;
        const int Buffer = 2_048;
        List<CanonicalPcmFrame> played = new List<CanonicalPcmFrame>();

        FadeOut.Ask(48_000, Buffer);
        try
        {
            while (!FadeOut.Silent)
            {
                CanonicalPcmFrame[] batch = new CanonicalPcmFrame[700];
                Array.Fill(batch, new CanonicalPcmFrame(Level, -(Level + 1)));
                FadeOut.Apply(batch);
                played.AddRange(batch);
            }
        }
        finally
        {
            FadeOut.Clear();
        }

        Assert.Equal(new CanonicalPcmFrame(Level, -(Level + 1)), played[0]);
        for (int index = 1; index < played.Count; index++)
            Assert.InRange((long)played[index].Left - played[index - 1].Left, 0, -(long)Level / Fading + 1);
        Assert.All(played.Skip(Fading), frame => Assert.Equal(new CanonicalPcmFrame(0, 0), frame));
        Assert.InRange(played.Count, Fading + Buffer, Fading + Buffer + 700);
    }

    #endregion
}
