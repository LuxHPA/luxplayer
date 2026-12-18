// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Engine;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// A stereo Opus decoder at 48 kHz in 16-bit PCM, which an embedding application supplies through
/// <see cref="AppConfig.OpusDecoders"/>. One thread at a time uses it. Each packet decodes to every unit its TOC declares,
/// and the player drops the pre-skip itself.
/// </summary>
public interface IOpusDecoder : IDisposable
{
    #region Constants

    /// <summary>
    /// The channels of the decoded frames: those of the render pipeline
    /// </summary>
    public const int CHANNELS = RawStream.StreamChannels;

    /// <summary>
    /// The frames of the longest Opus packet, 120 ms at 48 kHz
    /// </summary>
    public const int MAX_PACKET_FRAMES = AudioFormat.Opus.MaxPacketUnits;

    #endregion

    #region Public methods

    /// <summary>
    /// Decodes one packet into <paramref name="pcm"/>, interleaved
    /// </summary>
    /// <param name="packet">The packet</param>
    /// <param name="pcm">Receives the frames: <see cref="MAX_PACKET_FRAMES"/> frames hold any packet</param>
    /// <returns>The frames decoded</returns>
    /// <exception cref="OpusDecodeException">The decoder failed the packet, for the reason it gives</exception>
    int Decode(ReadOnlySpan<byte> packet, Span<short> pcm);

    /// <summary>
    /// Returns the decoder to the start of a stream
    /// </summary>
    /// <exception cref="OpusDecodeException">The decoder failed the reset, for the reason it gives</exception>
    void Reset();

    #endregion
}

/// <summary>
/// A failure of an <see cref="IOpusDecoder"/>: the player ends the epoch as a decode error
/// </summary>
public sealed class OpusDecodeException : Exception
{
    #region Constructor

    /// <summary>
    /// A failure for the reason in <paramref name="message"/>
    /// </summary>
    /// <param name="message">Why the decoder failed</param>
    public OpusDecodeException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// A failure caused by <paramref name="cause"/>
    /// </summary>
    /// <param name="message">Why the decoder failed</param>
    /// <param name="cause">The failure of the platform decoder</param>
    public OpusDecodeException(string message, Exception cause)
        : base(message, cause)
    {
    }

    #endregion
}
