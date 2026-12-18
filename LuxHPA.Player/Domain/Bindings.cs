// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;

namespace LuxHPA.Player.Domain;

/// <summary>
/// Output binding of a PCM stream on the endpoint of epoch <paramref name="Endpoint"/>; <paramref name="Rate"/> is
/// the client rate observed on the endpoint, the samples stay canonical stereo 32-bit
/// </summary>
/// <param name="Endpoint">Endpoint epoch the binding belongs to</param>
/// <param name="Rate">Client rate observed on the endpoint</param>
internal readonly record struct PcmBinding(EndpointEpoch Endpoint, SampleRate Rate);

/// <summary>
/// Output binding of a DSD stream: endpoint epoch, bitstream mode, DSD bit rate and the frame rate the device runs
/// at, which is the bit rate divided by the mode's quantum
/// </summary>
internal readonly record struct BitstreamBinding
{
    #region Constructor

    /// <summary>
    /// Holds the binding values the caller checks
    /// </summary>
    /// <param name="endpoint">Endpoint epoch the binding belongs to</param>
    /// <param name="mode">Bitstream mode of the output frames</param>
    /// <param name="bitrate">DSD bit rate per channel</param>
    /// <param name="clientRate">Output frames per second</param>
    private BitstreamBinding(EndpointEpoch endpoint, BitstreamMode mode, DsdBitRate bitrate, uint clientRate)
    {
        this.Endpoint = endpoint;
        this.Mode = mode;
        this.Bitrate = bitrate;
        this.ClientRate = clientRate;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Creates the binding when <paramref name="clientRate"/> is nonzero and <paramref name="clientRate"/> times the
    /// mode's quantum equals <paramref name="bitrate"/>
    /// </summary>
    /// <param name="endpoint">Endpoint epoch the binding belongs to</param>
    /// <param name="mode">Bitstream mode of the output frames</param>
    /// <param name="bitrate">DSD bit rate per channel</param>
    /// <param name="clientRate">Output frames per second</param>
    /// <param name="binding">The binding, meaningful only on success</param>
    /// <returns>True when the rates agree</returns>
    public static bool TryCreate(
        EndpointEpoch endpoint, BitstreamMode mode, DsdBitRate bitrate, uint clientRate, out BitstreamBinding binding)
    {
        binding = new BitstreamBinding(endpoint, mode, bitrate, clientRate);
        return clientRate != 0 && clientRate * mode.Quantum == bitrate.Value;
    }

    /// <summary>
    /// A count of this binding's output frames: DoP carrier frames, or native DSD frames
    /// </summary>
    /// <param name="count">Number of frames</param>
    /// <returns>The count in this binding's unit</returns>
    public OutputFrames Frames(ulong count) =>
        this.Mode == BitstreamMode.Dop ? OutputFrames.Dop(new CarrierFrames(count)) : OutputFrames.Native(new NativeDsdFrames(count));

    #endregion

    #region Properties

    /// <summary>
    /// Endpoint epoch the binding belongs to
    /// </summary>
    public EndpointEpoch Endpoint { get; }

    /// <summary>
    /// Bitstream mode of the output frames
    /// </summary>
    public BitstreamMode Mode { get; }

    /// <summary>
    /// DSD bit rate per channel
    /// </summary>
    public DsdBitRate Bitrate { get; }

    /// <summary>
    /// Output frames per second, never zero
    /// </summary>
    public uint ClientRate { get; }

    #endregion
}

/// <summary>
/// Format the renderer writes to the current endpoint. It fixes the unit of every output frame count on that
/// endpoint.
/// </summary>
internal readonly record struct OutputBinding
{
    #region Fields

    /// <summary>
    /// The PCM binding, when the output is PCM
    /// </summary>
    private readonly PcmBinding _pcm;

    /// <summary>
    /// The bitstream binding, when the output is DSD
    /// </summary>
    private readonly BitstreamBinding _bitstream;

    #endregion

    #region Constructor

    /// <summary>
    /// Holds one of the two bindings
    /// </summary>
    /// <param name="pcm">The PCM binding, default for a bitstream</param>
    /// <param name="bitstream">The bitstream binding, default for PCM</param>
    /// <param name="isBitstream">The binding carries DSD</param>
    private OutputBinding(PcmBinding pcm, BitstreamBinding bitstream, bool isBitstream)
    {
        this._pcm = pcm;
        this._bitstream = bitstream;
        this.IsBitstream = isBitstream;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// PCM output at a sample rate
    /// </summary>
    /// <param name="binding">The PCM binding</param>
    /// <returns>The output binding</returns>
    public static OutputBinding Pcm(PcmBinding binding) => new OutputBinding(binding, default, false);

    /// <summary>
    /// DSD output, native or DoP
    /// </summary>
    /// <param name="binding">The bitstream binding</param>
    /// <returns>The output binding</returns>
    public static OutputBinding Bitstream(BitstreamBinding binding) => new OutputBinding(default, binding, true);

    /// <summary>
    /// A count of this binding's output frames
    /// </summary>
    /// <param name="count">Number of frames</param>
    /// <returns>The count in this binding's unit</returns>
    public OutputFrames Frames(ulong count) => this.IsBitstream ? this._bitstream.Frames(count) : OutputFrames.Pcm(new PcmFrames(count));

    /// <summary>
    /// Compares the kind of unit of <paramref name="frames"/> with this binding's
    /// </summary>
    /// <param name="frames">The count to check</param>
    /// <returns>True when <paramref name="frames"/> is in this binding's unit</returns>
    public bool Validate(OutputFrames frames) => this.Frames(0).Unit == frames.Unit;

    #endregion

    #region Properties

    /// <summary>
    /// The binding carries DSD
    /// </summary>
    public bool IsBitstream { get; }

    /// <summary>
    /// The PCM binding, or null for a bitstream
    /// </summary>
    public PcmBinding? AsPcm => this.IsBitstream ? null : this._pcm;

    /// <summary>
    /// The bitstream binding, or null for PCM
    /// </summary>
    public BitstreamBinding? AsBitstream => this.IsBitstream ? this._bitstream : null;

    /// <summary>
    /// Endpoint epoch the binding belongs to
    /// </summary>
    public EndpointEpoch Endpoint => this.IsBitstream ? this._bitstream.Endpoint : this._pcm.Endpoint;

    /// <summary>
    /// Output frames per second: the sample rate for PCM, the carrier or native frame rate for DSD
    /// </summary>
    public uint ClientRate => this.IsBitstream ? this._bitstream.ClientRate : this._pcm.Rate.Value;

    #endregion
}

/// <summary>
/// The unit of an output frame count
/// </summary>
internal enum OutputUnit
{
    /// <summary>
    /// PCM frames, for a PCM binding
    /// </summary>
    Pcm,
    /// <summary>
    /// Native DSD frames, for a native bitstream binding
    /// </summary>
    Native,
    /// <summary>
    /// DoP carrier frames, for a DoP binding
    /// </summary>
    Dop,
}

/// <summary>
/// Frame count on the output, in the unit its binding fixes: PCM frames, native DSD frames or DoP carrier frames
/// </summary>
internal readonly record struct OutputFrames
{
    #region Constructor

    /// <summary>
    /// Holds a count with its unit
    /// </summary>
    /// <param name="unit">The unit of the count</param>
    /// <param name="count">The count</param>
    private OutputFrames(OutputUnit unit, ulong count)
    {
        this.Unit = unit;
        this.Count = count;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// PCM frames, for a PCM binding
    /// </summary>
    /// <param name="frames">The PCM frames</param>
    /// <returns>The output count</returns>
    public static OutputFrames Pcm(PcmFrames frames) => new OutputFrames(OutputUnit.Pcm, frames.Value);

    /// <summary>
    /// Native DSD frames, for a native bitstream binding
    /// </summary>
    /// <param name="frames">The native DSD frames</param>
    /// <returns>The output count</returns>
    public static OutputFrames Native(NativeDsdFrames frames) => new OutputFrames(OutputUnit.Native, frames.Value);

    /// <summary>
    /// DoP carrier frames, for a DoP binding
    /// </summary>
    /// <param name="frames">The carrier frames</param>
    /// <returns>The output count</returns>
    public static OutputFrames Dop(CarrierFrames frames) => new OutputFrames(OutputUnit.Dop, frames.Value);

    #endregion

    #region Properties

    /// <summary>
    /// The unit of the count
    /// </summary>
    public OutputUnit Unit { get; }

    /// <summary>
    /// The count, whatever its unit
    /// </summary>
    public ulong Count { get; }

    #endregion
}
