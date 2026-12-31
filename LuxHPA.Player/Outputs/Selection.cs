// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Outputs;

/// <summary>
/// How an open carries DSD, in the terms of a device query: not at all, DoP in one of
/// <see cref="Carriers"/>, or native DSD in one of <see cref="Words"/> with
/// <see cref="Bits"/> DSD bits per channel in a frame
/// </summary>
/// <param name="Carriers">The PCM samples DoP is carried in; null without DoP</param>
/// <param name="Words">The native DSD words; null without native DSD</param>
/// <param name="Bits">The DSD bits per channel in a frame of native DSD</param>
internal readonly record struct Bitstream(PcmFormat[]? Carriers, DsdWord[]? Words, uint Bits)
{
    #region Static fields

    /// <summary>
    /// Every PCM sample a DoP stream can be carried in
    /// </summary>
    private static readonly PcmFormat[] s_allCarriers =
    [
        PcmFormat.S16Le, PcmFormat.S16Be, PcmFormat.S24PackedLe, PcmFormat.S24PackedBe, PcmFormat.S24In32Le,
        PcmFormat.S32Le, PcmFormat.S32Be, PcmFormat.F32Le,
    ];

    #endregion

    #region Public methods

    /// <summary>
    /// How a device query names <paramref name="storage"/>
    /// </summary>
    /// <param name="storage">The DSD storage of the configuration</param>
    /// <returns>The DSD of a device query</returns>
    public static Bitstream Of(DsdFormat storage)
    {
        switch (storage)
        {
            case DsdFormat.DopS32LeftLe:
                return new Bitstream([PcmFormat.S32Le], null, 0);
            case DsdFormat.DopS32LeftBe:
                return new Bitstream([PcmFormat.S32Be], null, 0);
            case DsdFormat.Dop24In32Le:
                return new Bitstream([PcmFormat.S24In32Le], null, 0);
            case DsdFormat.DopPacked24Le:
                return new Bitstream([PcmFormat.S24PackedLe], null, 0);
            case DsdFormat.DopPacked24Be:
                return new Bitstream([PcmFormat.S24PackedBe], null, 0);
            case DsdFormat.U8:
                return new Bitstream(null, [DsdWord.U8], 8);
            case DsdFormat.U16Le:
                return new Bitstream(null, [DsdWord.U16Le], 16);
            case DsdFormat.U16Be:
                return new Bitstream(null, [DsdWord.U16Be], 16);
            case DsdFormat.U32Le:
                return new Bitstream(null, [DsdWord.U32Le], 32);
            case DsdFormat.U32Be:
            case DsdFormat.U32BeLsb:
                return new Bitstream(null, [DsdWord.U32Be], 32);
            default:
                return None;
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// No DSD
    /// </summary>
    public static Bitstream None => default;

    /// <summary>
    /// DoP in any carrier
    /// </summary>
    public static Bitstream AnyDop => new Bitstream(s_allCarriers, null, 0);

    #endregion
}

/// <summary>
/// A PCM rate with the deepest sample a device takes at it
/// </summary>
/// <param name="Rate">The rate in Hz</param>
/// <param name="Sample">The deepest sample the device takes at <paramref name="Rate"/></param>
internal readonly record struct PcmRate(uint Rate, PcmFormat Sample);

/// <summary>
/// The client rates an output takes without opening it: each PCM rate with the deepest
/// sample the device takes at it, highest rate first, and the DSD client rates of the
/// configured representation
/// </summary>
internal sealed class Accepted
{
    #region Fields

    /// <summary>
    /// The PCM rates, highest first
    /// </summary>
    private readonly PcmRate[] _pcm;

    /// <summary>
    /// The DSD client rates, highest first
    /// </summary>
    private readonly uint[] _bitstream;

    #endregion

    #region Constructor

    /// <summary>
    /// The rates of <paramref name="pcm"/> and <paramref name="bitstream"/>, each highest first
    /// </summary>
    /// <param name="pcm">The PCM rates, highest first</param>
    /// <param name="bitstream">The DSD client rates, highest first</param>
    private Accepted(PcmRate[] pcm, uint[] bitstream)
    {
        this._pcm = pcm;
        this._bitstream = bitstream;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// What <paramref name="query"/> reports for <paramref name="access"/>, or for any
    /// access when null: PCM in one of <paramref name="samples"/> and DSD as
    /// <paramref name="dsd"/>, at the client rates of <paramref name="wanted"/> when set
    /// </summary>
    /// <param name="query">What the device takes</param>
    /// <param name="access">The access the open asks for, null for any</param>
    /// <param name="samples">The samples the open may take, in the order of preference</param>
    /// <param name="dsd">How the open carries DSD</param>
    /// <param name="wanted">The client rates of the configuration, null for any</param>
    /// <returns>The accepted rates</returns>
    public static Accepted Read(
        DeviceQuery query, Access? access, IReadOnlyList<PcmFormat> samples, Bitstream dsd, IReadOnlyList<uint>? wanted)
    {
        List<PcmRate> pcm = new List<PcmRate>();
        List<uint> bitstream = new List<uint>();

        // Each rate keeps the deepest sample, the first of samples among equals
        foreach (PcmFormat sample in samples)
        {
            foreach (Support support in query.Supports)
            {
                if (support.Kind != SupportKind.Pcm || (access is not null && support.Access != Access.Any && support.Access != access)
                    || (PcmFormat)support.Format != sample)
                    continue;
                foreach (uint rate in support.Rates)
                {
                    int taken;

                    if (rate == 0 || (wanted is not null && !wanted.Contains(rate)))
                        continue;
                    taken = -1;
                    for (int index = 0; index < pcm.Count; index++)
                    {
                        if (pcm[index].Rate == rate)
                        {
                            taken = index;
                            break;
                        }
                    }
                    if (taken < 0)
                        pcm.Add(new PcmRate(rate, sample));
                    else if (SignalBits(sample) > SignalBits(pcm[taken].Sample))
                        pcm[taken] = new PcmRate(rate, sample);
                }
            }
        }
        // DoP carries 16 DSD bits a frame, native DSD the bits of its word
        foreach (Support support in query.Supports)
        {
            uint bits;

            if (access is not null && support.Access != Access.Any && support.Access != access)
                continue;
            if (support.Kind == SupportKind.Dop && dsd.Carriers is not null && dsd.Carriers.Contains((PcmFormat)support.Format))
                bits = 16;
            else if (support.Kind == SupportKind.NativeDsd && dsd.Words is not null && dsd.Words.Contains((DsdWord)support.Format))
                bits = dsd.Bits;
            else
                continue;
            foreach (uint rate in support.Rates)
            {
                uint clientRate;

                // Native DSD takes only the rates that hold whole words
                if (support.Kind == SupportKind.NativeDsd && rate % bits != 0)
                    continue;
                clientRate = rate / bits;
                if (clientRate == 0 || (wanted is not null && !wanted.Contains(clientRate)) || bitstream.Contains(clientRate))
                    continue;
                bitstream.Add(clientRate);
            }
        }
        bitstream.Sort();
        bitstream.Reverse();
        return new Accepted(pcm.OrderByDescending(entry => entry.Rate).ToArray(), bitstream.ToArray());
    }

    /// <summary>
    /// Whether <paramref name="binding"/> plays at a rate taken in its mode
    /// </summary>
    /// <param name="binding">The binding</param>
    /// <returns>Whether the output takes it</returns>
    public bool Allows(OutputBinding binding) => binding.IsBitstream
        ? this._bitstream.Contains(binding.ClientRate)
        : this.PcmSample(binding.ClientRate) is not null;

    /// <summary>
    /// The deepest sample the device takes at the PCM <paramref name="rate"/>
    /// </summary>
    /// <param name="rate">The PCM rate</param>
    /// <returns>The sample, null when the device takes no PCM at the rate</returns>
    public PcmFormat? PcmSample(uint rate)
    {
        foreach (PcmRate taken in this._pcm)
        {
            if (taken.Rate == rate)
                return taken.Sample;
        }
        return null;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The bits that carry the signal; a float sample carries the 24 bits of its mantissa
    /// </summary>
    /// <param name="sample">The sample</param>
    /// <returns>The bits</returns>
    private static uint SignalBits(PcmFormat sample)
    {
        switch (sample)
        {
            case PcmFormat.S16Le:
            case PcmFormat.S16Be:
                return 16;
            case PcmFormat.S32Le:
            case PcmFormat.S32Be:
                return 32;
            default:
                return 24;
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// The PCM rates, highest first
    /// </summary>
    public IReadOnlyList<uint> PcmRates => this._pcm.Select(entry => entry.Rate).ToArray();

    #endregion
}

/// <summary>
/// The formats the output accepts, learned at startup without opening it: stdout at its
/// configured rates, or a native output as its device query reports it. It maps a stream format
/// to the binding to open.
/// </summary>
internal sealed class Selection
{
    #region Static fields

    /// <summary>
    /// The base rates of the 44.1 and 48 kHz families
    /// </summary>
    private static readonly ulong[] s_dsdBases = [44_100UL, 48_000UL];

    #endregion

    #region Fields

    /// <summary>
    /// The formats of the stdout sink; null for a native output
    /// </summary>
    private readonly StdoutSelection? _stdout;

    /// <summary>
    /// The rates the native output takes; null for stdout
    /// </summary>
    private readonly Accepted? _accepted;

    /// <summary>
    /// The mode a DSD stream binds in on the native output; null when it takes no DSD
    /// </summary>
    private readonly BitstreamMode? _dsdMode;

    #endregion

    #region Constructor

    /// <summary>
    /// The selection of the stdout sink <paramref name="stdout"/>, or of a native output that takes
    /// <paramref name="accepted"/> with DSD in <paramref name="dsdMode"/>
    /// </summary>
    /// <param name="stdout">The formats of the stdout sink, null for a native output</param>
    /// <param name="accepted">The rates the native output takes, null for stdout</param>
    /// <param name="dsdMode">The mode a DSD stream binds in, null when it takes no DSD</param>
    private Selection(StdoutSelection? stdout, Accepted? accepted, BitstreamMode? dsdMode)
    {
        this._stdout = stdout;
        this._accepted = accepted;
        this._dsdMode = dsdMode;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// The selection of the output of <paramref name="config"/>. Stdout plays at its
    /// configured rates; a native output takes what <paramref name="query"/> reports its open
    /// accepts, at the rates of <paramref name="config"/> when set, unless the device read failed
    /// with <paramref name="failure"/>.
    /// </summary>
    /// <param name="config">The configuration</param>
    /// <param name="failure">The failure of the device read, if any</param>
    /// <param name="query">What the device read found</param>
    /// <param name="selection">The selection, null on an error</param>
    /// <returns>The error, null when the selection is made</returns>
    public static EndpointError? Create(AppConfig config, EndpointError? failure, DeviceQuery? query, out Selection selection)
    {
        selection = null!;
        if (config.Output == OutputTarget.Stdout)
        {
            if (StdoutSelection.Create(config.Stdout, config.Rates ?? [44_100u], out StdoutSelection? sink) is { } error)
                return error;
            selection = new Selection(sink, null, null);
            return null;
        }
        if (failure is { } queryError)
            return queryError;
        selection = Read(config, query!);
        return selection.PcmRates.Count == 0 ? EndpointError.Of(EndpointErrorKind.NoRate) : null;
    }

    /// <summary>
    /// The selection of the native output of <paramref name="config"/> as
    /// <paramref name="device"/> reports its open accepts, at the rates of <paramref name="config"/>
    /// when set: it may take no PCM rate at all
    /// </summary>
    /// <param name="config">The configuration</param>
    /// <param name="device">What the device read found</param>
    /// <returns>The selection</returns>
    public static Selection Read(AppConfig config, DeviceQuery device)
    {
        IReadOnlyList<uint>? wanted = config.Rates;
        PcmFormat[] samples;
        Access? access = null;
        Bitstream dsd;
        BitstreamMode? mode = BitstreamMode.Dop;
        switch (config.Output)
        {
            case OutputTarget.Alsa:
                samples = config.Alsa.Pcm is { } alsaPcm
                    ? [alsaPcm]
                    : [PcmFormat.S32Le, PcmFormat.S24In32Le, PcmFormat.S24PackedLe, PcmFormat.S16Le];
                access = config.Access == Access.Exclusive ? Access.Exclusive : null;
                dsd = config.Alsa.Bitstream is { } storage ? Bitstream.Of(storage) : Bitstream.None;
                mode = config.Alsa.Bitstream?.Mode;
                break;
            case OutputTarget.Oss:
                samples = config.Oss.Pcm is { } ossPcm ? [ossPcm] : [PcmFormat.S32Le, PcmFormat.S24PackedLe, PcmFormat.S16Le];
                dsd = new Bitstream(samples.Where(sample => sample == PcmFormat.S32Le || sample == PcmFormat.S24PackedLe).ToArray(), null, 0);
                break;
            case OutputTarget.Wasapi when config.Access == Access.Exclusive:
                samples = config.Wasapi.Pcm is { } wasapiPcm
                    ? [wasapiPcm]
                    : [PcmFormat.S32Le, PcmFormat.S24PackedLe, PcmFormat.S16Le];
                access = Access.Exclusive;
                dsd = Bitstream.Of(config.Wasapi.Dop);
                break;
            case OutputTarget.Wasapi:
                samples = [PcmFormat.S16Le, PcmFormat.S24PackedLe, PcmFormat.S24In32Le, PcmFormat.S32Le, PcmFormat.F32Le];
                access = Access.Shared;
                dsd = Bitstream.None;
                mode = null;
                break;
            case OutputTarget.Android:
                samples = AndroidSettings.PcmOrder;
                access = config.Access == Access.Exclusive ? Access.Exclusive : null;
                dsd = config.Dop ? Bitstream.Of(config.Android.Bitstream) : Bitstream.None;
                mode = config.Android.Bitstream.Mode;
                break;
            case OutputTarget.Asio:
                samples = Enum.GetValues<PcmFormat>();
                dsd = config.Asio.DsdMode == BitstreamMode.Native32
                    ? new Bitstream(null, [DsdWord.U32Be], 32)
                    : Bitstream.AnyDop;
                mode = config.Asio.DsdMode;
                break;
            default:
                samples = Enum.GetValues<PcmFormat>();
                access = config.Access;
                dsd = Bitstream.AnyDop;
                break;
        }
        return new Selection(null, Accepted.Read(device, access, samples, dsd, wanted), mode);
    }

    /// <summary>
    /// The deepest sample the output takes at the PCM <paramref name="rate"/>
    /// </summary>
    /// <param name="rate">The PCM rate</param>
    /// <returns>The sample, null when the output takes no PCM at the rate</returns>
    public PcmFormat? PcmSample(uint rate) => this._stdout is not null ? this._stdout.PcmSample(rate) : this._accepted!.PcmSample(rate);

    /// <summary>
    /// DSD bit rates per channel, DSD64 or higher on the 44.1 or 48 kHz family, that bind
    /// to a bitstream in <paramref name="mode"/>, highest first
    /// </summary>
    /// <param name="mode">The bitstream mode</param>
    /// <returns>The rates</returns>
    public IReadOnlyList<uint> BitstreamRates(BitstreamMode mode)
    {
        List<uint> rates = new List<uint>();

        foreach (uint rate in DsdRates())
        {
            if (DsdBitRate.Create(rate, out DsdBitRate bitrate) is not null)
                continue;
            if (this.BindingFor(CanonicalAudioFormat.Dsd(new CanonicalDsdFormat(bitrate)), new EndpointEpoch(0))?.AsBitstream is { } binding
                && binding.Mode == mode && binding.Bitrate == bitrate)
                rates.Add(rate);
        }
        rates.Sort();
        rates.Reverse();
        return rates;
    }

    /// <summary>
    /// The binding that plays <paramref name="format"/> on this output, if any: PCM at
    /// its rate, DSD in the mode of the configuration at the rate that mode gives
    /// </summary>
    /// <param name="format">The stream format</param>
    /// <param name="endpoint">The endpoint of the binding</param>
    /// <returns>The binding, null when the output does not play the format</returns>
    public OutputBinding? BindingFor(CanonicalAudioFormat format, EndpointEpoch endpoint)
    {
        if (this._stdout is not null)
            return this._stdout.Binding(format, endpoint);
        OutputBinding binding;
        if (format.AsDsd is { } dsd)
        {
            if (this._dsdMode is not { } mode || dsd.Rate.Value % mode.Quantum != 0
                || !BitstreamBinding.TryCreate(endpoint, mode, dsd.Rate, (uint)(dsd.Rate.Value / mode.Quantum), out BitstreamBinding bitstream))
                return null;
            binding = OutputBinding.Bitstream(bitstream);
        }
        else
        {
            binding = OutputBinding.Pcm(new PcmBinding(endpoint, format.AsPcm!.Value.Rate));
        }
        return this._accepted!.Allows(binding) ? binding : null;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// DSD bit rates per channel, DSD64 and higher on the 44.1 and 48 kHz families
    /// </summary>
    /// <returns>The rates, the 44.1 kHz family first, each lowest first</returns>
    private static List<uint> DsdRates()
    {
        List<uint> rates = new List<uint>();

        foreach (ulong rateBase in s_dsdBases)
        {
            for (int shift = 0; shift < 32; shift++)
            {
                ulong rate = rateBase * 64 << shift;

                if (rate > uint.MaxValue)
                    break;
                rates.Add((uint)rate);
            }
        }
        return rates;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The PCM rates the output accepts, highest first
    /// </summary>
    public IReadOnlyList<uint> PcmRates => this._stdout?.PcmRates ?? this._accepted!.PcmRates;

    /// <summary>
    /// The mode a DSD stream binds in on a native output, null when it takes no DSD
    /// </summary>
    public BitstreamMode? DsdMode => this._dsdMode;

    /// <summary>
    /// Whether some DSD rate, DSD64 or higher on the 44.1 or 48 kHz family, binds to a
    /// bitstream
    /// </summary>
    public bool HasBitstream
    {
        get
        {
            foreach (uint rate in DsdRates())
            {
                if (DsdBitRate.Create(rate, out DsdBitRate bitrate) is null
                    && this.BindingFor(CanonicalAudioFormat.Dsd(new CanonicalDsdFormat(bitrate)), new EndpointEpoch(0))?.IsBitstream == true)
                    return true;
            }
            return false;
        }
    }

    #endregion
}

/// <summary>
/// The native output and the stdout sink of a configuration: the device configuration of
/// the output library, the device query, and the owner of the output thread
/// </summary>
internal static class Endpoints
{
    #region Public methods

    /// <summary>
    /// One read of the device of <paramref name="config"/>, which keeps nothing open, as <see cref="Adopt"/> takes it.
    /// Stdout has no device.
    /// </summary>
    /// <param name="devices">The devices of the player</param>
    /// <param name="config">The configuration</param>
    /// <param name="query">What the device takes, null on an error</param>
    /// <returns>The error, null when the device was read</returns>
    public static EndpointError? QueryDevice(IOutputDevices devices, AppConfig config, out DeviceQuery? query)
    {
        query = null;
        if (config.Output == OutputTarget.Stdout)
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        if (devices.Device(OutputConfig(config)).Query(out DeviceQuery? read) is { } failure)
            return EndpointError.FromNative(failure);
        query = Adopt(config, read!);
        return null;
    }

    /// <summary>
    /// Whether <paramref name="config"/> names no device and opens the default of the system: Core Audio and WASAPI
    /// </summary>
    /// <param name="config">The configuration</param>
    /// <returns>Whether the device is the default of the system</returns>
    public static bool FollowsDefault(AppConfig config)
    {
        return (config.Output == OutputTarget.CoreAudio || config.Output == OutputTarget.Wasapi)
               && OutputConfig(config).Device is null;
    }

    /// <summary>
    /// Whether an open of <paramref name="config"/> now reaches another device than <paramref name="id"/>. A shared
    /// read, which leaves the rate and the format of the device as they are, tells the id of the default; a default
    /// that takes no shared stream counts as moved
    /// </summary>
    /// <param name="devices">The devices of the player</param>
    /// <param name="config">The configuration</param>
    /// <param name="id">The id the last read of the default found</param>
    /// <returns>Whether the default is to be read again</returns>
    public static bool DefaultMoved(IOutputDevices devices, AppConfig config, string? id)
    {
        OutputConfig device;

        if (!FollowsDefault(config))
            return false;
        device = OutputConfig(config) with { Access = Access.Shared, PcmFormat = null, DsdFormat = null };
        return devices.Device(device).Query(out DeviceQuery? found) is not null || found!.Id != id;
    }

    /// <summary>
    /// <paramref name="read"/> as <paramref name="config"/> takes it: on Android without the PCM rates above the
    /// maximum rate, with the PCM supports left without a rate dropped; with ALSA and native DSD, the DSD storage of
    /// <paramref name="config"/> becomes the one of the native word the read declares
    /// </summary>
    /// <param name="config">The configuration</param>
    /// <param name="read">What the read of the device found</param>
    /// <returns>What the device takes for <paramref name="config"/></returns>
    public static DeviceQuery Adopt(AppConfig config, DeviceQuery read)
    {
        DeviceQuery query = read;

        if (config.Output == OutputTarget.Android && config.Android.MaxRate is { } maxRate)
        {
            List<Support> supports = new List<Support>();

            foreach (Support support in query.Supports)
            {
                List<uint> rates;

                if (support.Kind != SupportKind.Pcm)
                {
                    supports.Add(support);
                    continue;
                }
                rates = new List<uint>();
                foreach (uint rate in support.Rates)
                {
                    if (rate <= maxRate)
                        rates.Add(rate);
                }
                if (rates.Count > 0)
                    supports.Add(support with { Rates = [.. rates] });
            }
            query = query with { Supports = [.. supports] };
        }
        if (config.Output == OutputTarget.Alsa && config.Alsa.NativeDsd)
            config.Alsa.Bitstream = DeclaredStorage(query, config.Access == Access.Exclusive ? Access.Exclusive : null);
        return query;
    }

    /// <summary>
    /// The storage of the native DSD word <paramref name="query"/> declares for <paramref name="access"/>, or for any
    /// access when null, that native DSD takes: the word that reaches the highest DSD rate, then the one with
    /// the most rates, then the widest, then the first the query lists. Only the rates that hold whole words count.
    /// </summary>
    /// <param name="query">What the device takes</param>
    /// <param name="access">The access the open asks for, null for any</param>
    /// <returns>The storage, null when the device declares no native DSD</returns>
    internal static DsdFormat? DeclaredStorage(DeviceQuery query, Access? access)
    {
        DsdFormat? best = null;
        uint bestBits = 0;
        uint bestHighest = 0;
        int bestCount = 0;

        foreach (Support support in query.Supports)
        {
            uint bits;
            uint highest;
            int count;

            if (support.Kind != SupportKind.NativeDsd || (access is not null && support.Access != Access.Any && support.Access != access))
                continue;
            DsdFormat? word = (DsdWord)support.Format switch
            {
                DsdWord.U8 => DsdFormat.U8,
                DsdWord.U16Le => DsdFormat.U16Le,
                DsdWord.U16Be => DsdFormat.U16Be,
                DsdWord.U32Le => DsdFormat.U32Le,
                DsdWord.U32Be => DsdFormat.U32Be,
                _ => null,
            };
            if (word is not { } storage)
                continue;
            bits = Bitstream.Of(storage).Bits;
            highest = 0;
            count = 0;
            foreach (uint rate in support.Rates)
            {
                if (rate == 0 || rate % bits != 0)
                    continue;
                highest = Math.Max(highest, rate);
                count++;
            }
            if (count == 0 || (highest, count, bits).CompareTo((bestHighest, bestCount, bestBits)) <= 0)
                continue;
            best = storage;
            bestBits = bits;
            bestHighest = highest;
            bestCount = count;
        }
        return best;
    }

    /// <summary>
    /// The owner of the output <paramref name="config"/> names, with its connected ports;
    /// nothing is opened until the owner runs and receives a command. <paramref name="reactor"/>
    /// wakes the control loop. Run the returned function on the output thread.
    /// </summary>
    /// <param name="devices">The devices of the player</param>
    /// <param name="config">The configuration</param>
    /// <param name="clock">The clock of the owner turns</param>
    /// <param name="reactor">Wakes the control loop</param>
    /// <param name="ports">The connected ports of the owner</param>
    /// <param name="run">The body of the output thread, null on an error</param>
    /// <returns>The error, null when the owner is created</returns>
    public static EndpointError? Create(
        IOutputDevices devices, AppConfig config, IClockPort clock, Action reactor, out EndpointPorts ports,
        out Func<EndpointError?> run)
    {
        run = null!;
        if (config.Output == OutputTarget.Stdout)
        {
            StdoutWriter writer = new StdoutWriter();
            if (StdoutOwner.Create(
                    writer, config.Stdout, config.Rates ?? [44_100u], AppConfig.Block,
                    TimeSpan.FromMilliseconds(10), reactor, out StdoutOwner? sink, out ports) is { } error)
            {
                writer.Dispose();
                return error;
            }
            run = () =>
            {
                try
                {
                    return sink.Run(clock);
                }
                finally
                {
                    writer.Dispose();
                }
            };
            return null;
        }
        OutputConfig device = OutputConfig(config);
        NativeRequests requests = new NativeRequests(
            (uint)(device.PcmFormat ?? 0), device.DsdFormat ?? DsdFormat.DopS32LeftLe, config.Access, config.Volume,
            config.Output);
        NativeOwner owner = new NativeOwner(devices.Device(device), requests, NativeLimits.Default, reactor, out ports);
        run = () => owner.Run(clock);
        return null;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The device configuration of the native output of <paramref name="config"/>
    /// </summary>
    /// <param name="config">The configuration</param>
    /// <returns>The device configuration</returns>
    private static OutputConfig OutputConfig(AppConfig config) => config.Output switch
    {
        OutputTarget.Alsa => new OutputConfig
        {
            Backend = Backend.Alsa, Device = config.Alsa.Device, Mixer = config.Alsa.Mixer?.Name,
            MixerIndex = config.Alsa.Mixer?.Index ?? 0, Access = config.Access, Volume = config.Volume,
            PcmFormat = config.Alsa.Pcm, DsdFormat = config.Alsa.Bitstream, Priority = config.Alsa.Priority,
            AlsaBufferFrames = config.Alsa.BufferFrames, AlsaBufferMs = config.Alsa.BufferMs,
            AlsaPeriodFrames = config.Alsa.PeriodFrames, AlsaPeriodCount = config.Alsa.PeriodCount,
            AlsaIo = config.Alsa.Io, AlsaFlags = config.Alsa.Flags,
        },
        OutputTarget.Oss => new OutputConfig
        {
            Backend = Backend.Oss, Device = config.Oss.Device, Access = config.Access, Volume = config.Volume,
            PcmFormat = config.Oss.Pcm, OssBufferMs = config.Oss.BufferMs,
        },
        OutputTarget.Wasapi => new OutputConfig
        {
            Backend = Backend.Wasapi, Device = config.Wasapi.Endpoint, Access = config.Access, Volume = config.Volume,
            PcmFormat = config.Wasapi.Pcm,
            DsdFormat = config.Access == Access.Exclusive && config.Dop ? config.Wasapi.Dop : null,
            LatencyMs = (uint)Math.Min(config.Wasapi.LatencyMs, uint.MaxValue),
        },
        OutputTarget.Asio => new OutputConfig
        {
            Backend = Backend.Asio, Device = config.Asio.Clsid, Mixer = config.Asio.VolumeEndpoint,
            Access = config.Access, Volume = config.Volume,
            DsdFormat = DsdFormat.ForRawLe(config.Asio.DsdMode, new PackedBytes(4)),
            LatencyMs = (uint)Math.Min(config.Asio.LatencyMs, uint.MaxValue),
        },
        OutputTarget.Android => new OutputConfig
        {
            Backend = config.Android.Driver!.Value, Device = config.Android.OutputId, Access = config.Access,
            Volume = config.Volume, DsdFormat = config.Dop ? config.Android.Bitstream : null,
        },
        _ => new OutputConfig
        {
            Backend = Backend.CoreAudio, Device = config.CoreAudioDevice, Access = config.Access, Volume = config.Volume,
            DsdFormat = config.Dop ? DsdFormat.DopS32LeftLe : null,
        },
    };

    #endregion
}
