// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.Domain;

/// <summary>
/// What an output's buffers carry
/// </summary>
internal enum RepresentationKind
{
    /// <summary>
    /// PCM
    /// </summary>
    Pcm,
    /// <summary>
    /// DSD carried as DoP
    /// </summary>
    Dop,
    /// <summary>
    /// Native DSD
    /// </summary>
    NativeDsd,
}

/// <summary>
/// Storage the player writes into an output's buffers: PCM, DSD over PCM (DoP), or native DSD
/// </summary>
internal readonly record struct OutputRepresentation
{
    #region Constructor

    /// <summary>
    /// Holds the kind with its storage format
    /// </summary>
    /// <param name="kind">What the buffers carry</param>
    /// <param name="pcm">The PCM storage, default unless <see cref="RepresentationKind.Pcm"/></param>
    /// <param name="dsd">The DSD storage, default for <see cref="RepresentationKind.Pcm"/></param>
    private OutputRepresentation(RepresentationKind kind, PcmFormat pcm, DsdFormat dsd)
    {
        this.Kind = kind;
        this.PcmFormat = pcm;
        this.DsdFormat = dsd;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// PCM in this storage format
    /// </summary>
    /// <param name="format">The PCM storage format</param>
    /// <returns>The representation</returns>
    public static OutputRepresentation Pcm(PcmFormat format) => new OutputRepresentation(RepresentationKind.Pcm, format, default);

    /// <summary>
    /// DSD carried as DoP in this storage format
    /// </summary>
    /// <param name="format">The DoP storage format</param>
    /// <returns>The representation</returns>
    public static OutputRepresentation Dop(DsdFormat format) => new OutputRepresentation(RepresentationKind.Dop, default, format);

    /// <summary>
    /// Native DSD in this storage format
    /// </summary>
    /// <param name="format">The native DSD storage format</param>
    /// <returns>The representation</returns>
    public static OutputRepresentation NativeDsd(DsdFormat format) => new OutputRepresentation(RepresentationKind.NativeDsd, default, format);

    #endregion

    #region Properties

    /// <summary>
    /// What the buffers carry
    /// </summary>
    public RepresentationKind Kind { get; }

    /// <summary>
    /// The PCM storage, for <see cref="RepresentationKind.Pcm"/>
    /// </summary>
    public PcmFormat PcmFormat { get; }

    /// <summary>
    /// The DSD storage, for <see cref="RepresentationKind.Dop"/> and <see cref="RepresentationKind.NativeDsd"/>
    /// </summary>
    public DsdFormat DsdFormat { get; }

    /// <summary>
    /// Bytes per channel of one output frame, padding included
    /// </summary>
    public ulong SampleBytes =>
        this.Kind == RepresentationKind.Pcm ? this.PcmFormat.SampleBytes.Value : this.DsdFormat.SampleBytes;

    #endregion
}
