// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Session;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.Engine;

/// <summary>
/// The audio of an epoch on its way from the wire into the pool producer: <see cref="RawStream"/> for PCM and DSD,
/// <see cref="OpusStream"/> for Opus. The epoch pushes the blocks of the audio lane into it, the pool gives the played
/// blocks back through it, and the wire credit follows the bytes it gives back.
/// </summary>
internal interface IAudioStream
{
    #region Methods

    /// <summary>
    /// Records the units of the next block, before its data is pushed
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="units">The units the block declares</param>
    /// <returns>The error, null when the units were recorded</returns>
    RawError? Declare(PoolProducer producer, uint units);

    /// <summary>
    /// Takes as much of a protocol block as fits and returns the bytes taken, 0 when there is no room. The caller
    /// commits wire flow control only for the bytes taken.
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="data">The data of the block, or the rest of it</param>
    /// <param name="copied">The bytes taken</param>
    /// <returns>The error, null when the data was taken or there was no room</returns>
    RawError? Push(PoolProducer producer, ReadOnlySpan<byte> data, out int copied);

    /// <summary>
    /// Sets the output frames the opened device takes before it can play without starving, at most half of
    /// <paramref name="poolBytes"/>
    /// </summary>
    /// <param name="frames">The frames the device takes</param>
    /// <param name="poolBytes">The bytes of the pool</param>
    void SetDeviceNeed(ulong frames, ulong poolBytes);

    /// <summary>
    /// Records that playback started
    /// </summary>
    void SetPlaying();

    /// <summary>
    /// Publishes what the renderer needs now: whole output frames as a short block when the renderer holds less than
    /// the device's need, or at most the block it is playing. A slot or descriptor shortage leaves them for a retry.
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <returns>The error, null when the stream published what it could</returns>
    RawError? TryFlush(PoolProducer producer);

    /// <summary>
    /// Publishes the rest of the stream, then the producer End. When a slot or queue is temporarily full it answers
    /// <see cref="FinishProgress.Pending"/> and the next call resumes where it stopped.
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="progress">Whether production ended</param>
    /// <returns>The error, null when the stream progressed</returns>
    RawError? TryFinish(PoolProducer producer, out FinishProgress progress);

    /// <summary>
    /// Ends production as failed, dropping what the stream holds. Does nothing once the stream finished.
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <returns>The error, null when production ended</returns>
    RawError? Fail(PoolProducer producer);

    /// <summary>
    /// Reclaims one returned slot with its descriptor and returns the wire bytes it stands for, as credit for the
    /// sender
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="bytes">The wire bytes, 0 when no slot came back</param>
    /// <returns>The error, null when the slot was reclaimed or none came back</returns>
    RawError? Reclaim(PoolProducer producer, out ulong bytes);

    /// <summary>
    /// The wire bytes the sender may have outstanding for a pool of <paramref name="poolBytes"/>
    /// </summary>
    /// <param name="poolBytes">The bytes of the pool</param>
    /// <returns>The bytes of the credit window</returns>
    ulong CreditWindow(ulong poolBytes);

    #endregion

    #region Properties

    /// <summary>
    /// The bytes of a full block, which a pool slot holds
    /// </summary>
    int BlockBytesOfSlot { get; }

    /// <summary>
    /// True once production ended through <see cref="TryFinish"/> or <see cref="Fail"/>; no more blocks are accepted
    /// </summary>
    bool Finished { get; }

    /// <summary>
    /// Some published block has not come back to the pool yet
    /// </summary>
    bool HoldsSlots { get; }

    /// <summary>
    /// Whether the received audio covers the device's need, or is the whole stream
    /// </summary>
    bool StartReady { get; }

    /// <summary>
    /// The wire units the output took back and the units the stream dropped: the received units that no longer count
    /// as buffered
    /// </summary>
    ulong PassedUnits { get; }

    /// <summary>
    /// The wire units the stream dropped instead of passing them to the output: they count as played
    /// </summary>
    ulong DroppedUnits { get; }

    #endregion
}

/// <summary>
/// The stream of each wire format
/// </summary>
internal static class AudioStreams
{
    #region Public methods

    /// <summary>
    /// Admits the stream of <paramref name="prepare"/> as the one segment of the controller's playback epoch
    /// </summary>
    /// <param name="controller">The engine controller</param>
    /// <param name="producer">The pool producer</param>
    /// <param name="prepare">The <c>Prepare</c> of the epoch</param>
    /// <param name="layout">The wire layout of the output binding</param>
    /// <param name="opus">The Opus decoder of the output, for an Opus epoch; null when the player decodes no Opus</param>
    /// <param name="stream">The stream, null on an error</param>
    /// <returns>The error, null when the stream is admitted</returns>
    public static RawError? Prepare(
        EngineController controller, PoolProducer producer, ControlMessage.Prepare prepare, WireLayout layout, IOpusDecoder? opus,
        out IAudioStream stream)
    {
        RawError? error;

        if (prepare.Format is AudioFormat.Opus format)
        {
            // Only a player with a decoder declares Opus
            if (opus is null)
            {
                stream = null!;
                return RawError.Of(RawErrorKind.Format);
            }
            error = OpusStream.Prepare(controller, producer, format, prepare.CodecDelayUnits ?? 0, opus, out OpusStream opusStream);
            stream = opusStream;
        }
        else
        {
            error = RawStream.Prepare(controller, producer, prepare.Format, layout, out RawStream rawStream);
            stream = rawStream;
        }
        return error;
    }

    /// <summary>
    /// Canonical engine format for a wire format, or <see cref="RawErrorKind.Format"/> when no stream takes it
    /// </summary>
    /// <param name="format">The wire format</param>
    /// <param name="canonical">The canonical format</param>
    /// <returns>The error, null when a stream takes the format</returns>
    public static RawError? CanonicalFormat(AudioFormat format, out CanonicalAudioFormat canonical) =>
        format is AudioFormat.Opus opus ? OpusStream.CanonicalFormat(opus, out canonical) : RawStream.CanonicalFormat(format, out canonical);

    #endregion
}
