// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Outputs;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;
using System.Reflection;
using System.Text;
using DsdWord = LuxHPA.Protocol.Messages.DsdWord;
using OutputDsdWord = LuxHPA.Output.DsdWord;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// What the player declares about itself to the server: its version and platform, the start options that shape the
/// output, the device with what it takes, and the buffer the last open applied
/// </summary>
internal static class Info
{
    #region Public methods

    /// <summary>
    /// The information of a player started with <paramref name="config"/>, with its device as
    /// <paramref name="failure"/> and <paramref name="query"/> read it
    /// </summary>
    /// <param name="config">The configuration the player started with</param>
    /// <param name="failure">The cause of a failed read of the device, null when the read succeeded</param>
    /// <param name="query">What the read of the device found</param>
    /// <returns>The information of the player</returns>
    public static PlayerInfo PlayerInfo(AppConfig config, EndpointError? failure, DeviceQuery? query) =>
        Player() with { Options = Options(config), Device = Device(config, failure, query) };

    /// <summary>
    /// The version and the platform of the player, without options and device: those of a player the LuxDSP server
    /// has not configured yet
    /// </summary>
    /// <returns>The information of the player</returns>
    public static PlayerInfo Player()
    {
        HostSystem host = Host.System();

        return new PlayerInfo
        {
            Version = new PlayerVersion
            {
                Version = typeof(Info).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
            },
            Platform = new PlayerPlatform
            {
                Os = Host.Os,
                OsVersion = host.Release is null ? null : Text(host.Release),
                Arch = Host.Arch,
                HostName = host.HostName is null ? null : Text(host.HostName),
            },
            Options = null,
            Device = null,
        };
    }

    /// <summary>
    /// The PCM sample of the device as the protocol names it
    /// </summary>
    /// <param name="storage">The PCM sample of the output</param>
    /// <returns>The protocol sample</returns>
    public static DeviceSample Sample(PcmFormat storage)
    {
        return storage switch
        {
            PcmFormat.S16Le => DeviceSample.S16Le,
            PcmFormat.S16Be => DeviceSample.S16Be,
            PcmFormat.S24PackedLe => DeviceSample.S24PackedLe,
            PcmFormat.S24PackedBe => DeviceSample.S24PackedBe,
            PcmFormat.S24In32Le => DeviceSample.S24In32Le,
            PcmFormat.S32Le => DeviceSample.S32Le,
            PcmFormat.S32Be => DeviceSample.S32Be,
            _ => DeviceSample.F32Le,
        };
    }

    /// <summary>
    /// The access as the protocol names it
    /// </summary>
    /// <param name="access">The access of the output</param>
    /// <returns>The protocol access</returns>
    public static DeviceAccess Access(Access access)
    {
        return access == LuxHPA.Output.Access.Exclusive ? DeviceAccess.Exclusive : DeviceAccess.Shared;
    }

    /// <summary>
    /// The volume mode as the protocol names it
    /// </summary>
    /// <param name="volume">The volume mode of the player</param>
    /// <returns>The protocol volume control</returns>
    public static VolumeControl Volume(VolumeMode volume)
    {
        return volume switch
        {
            VolumeMode.Software => VolumeControl.Software,
            VolumeMode.Hardware => VolumeControl.Hardware,
            _ => VolumeControl.Fixed,
        };
    }

    /// <summary>
    /// The device of <paramref name="config"/> as its read found it: what <paramref name="query"/> reports, or the
    /// configured device with the cause <paramref name="failure"/> of a failed read
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="failure">The cause of a failed read of the device, null when the read succeeded</param>
    /// <param name="query">What the read of the device found</param>
    /// <returns>The device, without an applied buffer</returns>
    public static DeviceInfo Device(AppConfig config, EndpointError? failure, DeviceQuery? query)
    {
        OutputBackend backend;
        string configured;
        bool read = config.Output != OutputTarget.Stdout;
        DeviceQuery? device = read && failure is null ? query : null;

        switch (config.Output)
        {
            case OutputTarget.Stdout:
                backend = OutputBackend.Stdout;
                configured = "-";
                break;
            case OutputTarget.Alsa:
                backend = OutputBackend.Alsa;
                configured = config.Alsa.Device;
                break;
            case OutputTarget.Oss:
                backend = OutputBackend.Oss;
                configured = config.Oss.Device;
                break;
            case OutputTarget.CoreAudio:
                backend = OutputBackend.CoreAudio;
                configured = config.CoreAudioDevice ?? "default";
                break;
            case OutputTarget.Wasapi:
                backend = OutputBackend.Wasapi;
                configured = config.Wasapi.Endpoint ?? "default";
                break;
            case OutputTarget.Android:
                backend = OutputBackend.External(config.Android.Name!);
                configured = config.Android.Name!;
                break;
            default:
                backend = OutputBackend.Asio;
                configured = config.Asio.Clsid;
                break;
        }
        return new DeviceInfo
        {
            Backend = backend,
            Id = (device?.Id is { } id ? Text(id) : null) ?? Text(configured) ?? "default",
            Name = device?.Name is { } name ? Text(name) : null,
            Capabilities = device is null ? null : Capabilities(device),
            QueryError = read && failure is { } error ? Text(error.ToString()) : null,
            Applied = null,
        };
    }

    /// <summary>
    /// The buffer <paramref name="opened"/> applied: <paramref name="declared"/> itself when it says the same, so
    /// that the turns of an unchanged output allocate nothing
    /// </summary>
    /// <param name="opened">The open endpoint</param>
    /// <param name="output">The output target of the player</param>
    /// <param name="declared">The buffer declared last</param>
    /// <returns>The applied buffer, null for stdout, which has no device buffer</returns>
    public static AppliedBuffer? Applied(OpenedEndpoint opened, OutputTarget output, AppliedBuffer? declared)
    {
        uint rate;
        uint? buffer;
        uint? period;
        uint? delayUs;

        if (opened.Native is not { } native)
            return null;
        rate = opened.Binding.ClientRate;
        buffer = native.BufferFrames <= uint.MaxValue ? (uint)native.BufferFrames : null;
        period = output == OutputTarget.CoreAudio || output == OutputTarget.Asio || native.PeriodFrames > uint.MaxValue
            ? null
            : (uint)native.PeriodFrames;
        delayUs = Client.DeviceDelay(opened, output) is { } delay
            ? (uint)Math.Min(delay.Ticks / 10, uint.MaxValue)
            : null;
        if (declared is not null && declared.SampleRateHz == rate && declared.BufferFrames == buffer
            && declared.PeriodFrames == period && declared.DelayUs == delayUs)
            return declared;
        return new AppliedBuffer
        {
            SampleRateHz = rate,
            BufferFrames = buffer,
            PeriodFrames = period,
            DelayUs = delayUs,
        };
    }

    /// <summary>
    /// The start options of <paramref name="config"/> that shape the output
    /// </summary>
    /// <param name="config">The configuration the player started with</param>
    /// <returns>The start options</returns>
    public static StartOptions Options(AppConfig config)
    {
        DeviceSample? pcmSample = null;
        string? mixer = null;
        BufferRequest? deviceBuffer = null;
        PeriodRequest? devicePeriod = null;
        OutputIo? io = null;
        uint? priority = null;
        DsdOutput? dsd = null;

        switch (config.Output)
        {
            case OutputTarget.Stdout:
                pcmSample = Sample(config.Stdout.Format);
                dsd = config.Stdout.DsdMode switch
                {
                    BitstreamMode.Native8 => new DsdOutput.Native { Word = DsdWord.U8 },
                    BitstreamMode.Native16 => new DsdOutput.Native { Word = DsdWord.U16Le },
                    BitstreamMode.Native32 => new DsdOutput.Native { Word = DsdWord.U32Le },
                    _ => new DsdOutput.Dop { Carrier = Sample(config.Stdout.Format) },
                };
                break;
            case OutputTarget.Alsa:
            {
                AlsaSettings alsa = config.Alsa;

                pcmSample = alsa.Pcm is { } pcm ? Sample(pcm) : null;
                mixer = alsa.Mixer is { } control ? Text(control.Name) : null;
                deviceBuffer = alsa.BufferFrames != 0
                    ? new BufferRequest(BufferRequestUnit.Frames, (uint)Math.Min(alsa.BufferFrames, uint.MaxValue))
                    : new BufferRequest(BufferRequestUnit.Milliseconds, alsa.BufferMs);
                devicePeriod = alsa.PeriodFrames != 0
                    ? new PeriodRequest(PeriodRequestUnit.Frames, (uint)Math.Min(alsa.PeriodFrames, uint.MaxValue))
                    : new PeriodRequest(PeriodRequestUnit.Count, alsa.PeriodCount);
                io = alsa.Io switch
                {
                    AlsaIo.Rw => OutputIo.ReadWrite,
                    AlsaIo.Mmap => OutputIo.MemoryMapped,
                    _ => OutputIo.Auto,
                };
                priority = alsa.Priority;
                dsd = alsa.Bitstream is { } storage ? DsdStorage(storage) : null;
                break;
            }
            case OutputTarget.Oss:
                pcmSample = config.Oss.Pcm is { } ossPcm ? Sample(ossPcm) : null;
                deviceBuffer = new BufferRequest(BufferRequestUnit.Milliseconds, config.Oss.BufferMs);
                dsd = new DsdOutput.Dop { Carrier = pcmSample };
                break;
            case OutputTarget.CoreAudio:
                dsd = new DsdOutput.Dop { Carrier = null };
                break;
            case OutputTarget.Wasapi:
                pcmSample = config.Wasapi.Pcm is { } wasapiPcm ? Sample(wasapiPcm) : null;
                deviceBuffer = config.Wasapi.LatencyMs == 0
                    ? null
                    : new BufferRequest(BufferRequestUnit.Milliseconds, (uint)Math.Min(config.Wasapi.LatencyMs, uint.MaxValue));
                dsd = DsdStorage(config.Wasapi.Dop);
                break;
            case OutputTarget.Android:
                dsd = DsdStorage(config.Android.Bitstream);
                break;
            case OutputTarget.Asio:
                mixer = config.Asio.VolumeEndpoint is { } endpoint ? Text(endpoint) : null;
                // The binding takes the DSD bytes of the driver in 32-bit words, in time order
                dsd = config.Asio.DsdMode == BitstreamMode.Dop
                    ? new DsdOutput.Dop { Carrier = null }
                    : new DsdOutput.Native { Word = DsdWord.U32Be };
                break;
        }
        return new StartOptions
        {
            Dsd = config.DeclaresDsd ? dsd : null,
            RatesHz = config.Rates is { } rates ? [.. rates.Order()] : null,
            PcmSample = pcmSample,
            Access = Access(config.Access),
            Volume = Volume(config.Volume),
            FollowsMusicServer = config.FollowsMusicServer,
            Mixer = mixer,
            OutputBufferBytes = (uint)Math.Min(config.OutputBytes, uint.MaxValue),
            DeviceBuffer = deviceBuffer,
            DevicePeriod = devicePeriod,
            Io = io,
            RealtimePriority = priority,
            RateChangeDelayMs = config.RateDelayMs,
            DsdSwitchDelayMs = config.DsdDelayMs,
        };
    }

    /// <summary>
    /// <paramref name="value"/> as information text: without control characters, trimmed, and cut to
    /// <see cref="ProtocolLimits.MaxInfoText"/> bytes
    /// </summary>
    /// <param name="value">The text to clean</param>
    /// <returns>The information text, null when nothing is left</returns>
    public static string? Text(string value)
    {
        StringBuilder clean = new StringBuilder(value.Length);
        string text;

        foreach (Rune rune in value.EnumerateRunes())
            if (!Rune.IsControl(rune))
                clean.Append(rune.ToString());
        text = clean.ToString().Trim();
        while (Encoding.UTF8.GetByteCount(text) > ProtocolLimits.MaxInfoText)
            text = Diagnostics.Log.Cut(text, ProtocolLimits.MaxInfoText).TrimEnd();
        return text.Length == 0 ? null : text;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// What <paramref name="device"/> takes, as the output library read it
    /// </summary>
    /// <param name="device">What the read of the device found</param>
    /// <returns>The capabilities of the device</returns>
    private static DeviceCapabilities Capabilities(DeviceQuery device)
    {
        List<PcmSupport> pcm = new List<PcmSupport>();
        List<NativeDsdSupport> native = new List<NativeDsdSupport>();
        List<DopSupport> dop = new List<DopSupport>();

        foreach (Support support in device.Supports)
        {
            ValueList<uint> rates = [.. support.Rates];

            switch (support.Kind)
            {
                case SupportKind.Pcm:
                    pcm.Add(new PcmSupport
                    {
                        Sample = Sample((PcmFormat)support.Format),
                        Access = SupportAccess(support.Access),
                        RatesHz = rates,
                        Range = support.RangeMinHz == 0 && support.RangeMaxHz == 0
                            ? null
                            : new RateRange { MinHz = support.RangeMinHz, MaxHz = support.RangeMaxHz },
                    });
                    break;
                case SupportKind.NativeDsd:
                    native.Add(new NativeDsdSupport
                    {
                        Word = (OutputDsdWord)support.Format switch
                        {
                            OutputDsdWord.U8 => DsdWord.U8,
                            OutputDsdWord.U16Le => DsdWord.U16Le,
                            OutputDsdWord.U16Be => DsdWord.U16Be,
                            OutputDsdWord.U32Le => DsdWord.U32Le,
                            _ => DsdWord.U32Be,
                        },
                        Access = SupportAccess(support.Access),
                        BitRatesHz = rates,
                    });
                    break;
                default:
                    dop.Add(new DopSupport
                    {
                        Carrier = Sample((PcmFormat)support.Format),
                        Access = SupportAccess(support.Access),
                        BitRatesHz = rates,
                    });
                    break;
            }
        }
        return new DeviceCapabilities { Pcm = [.. pcm], NativeDsd = [.. native], Dop = [.. dop] };
    }

    /// <summary>
    /// The DSD representation of a backend that names its storage
    /// </summary>
    /// <param name="storage">The DSD storage of the backend</param>
    /// <returns>The protocol representation, null for a storage the protocol does not name</returns>
    private static DsdOutput? DsdStorage(DsdFormat storage)
    {
        switch (storage)
        {
            case DsdFormat.U8:
            case DsdFormat.U8Lsb:
                return new DsdOutput.Native { Word = DsdWord.U8 };
            case DsdFormat.U16Le:
                return new DsdOutput.Native { Word = DsdWord.U16Le };
            case DsdFormat.U16Be:
                return new DsdOutput.Native { Word = DsdWord.U16Be };
            case DsdFormat.U32Le:
                return new DsdOutput.Native { Word = DsdWord.U32Le };
            case DsdFormat.U32Be:
            case DsdFormat.U32BeLsb:
                return new DsdOutput.Native { Word = DsdWord.U32Be };
            case DsdFormat.DopS32LeftLe:
                return new DsdOutput.Dop { Carrier = DeviceSample.S32Le };
            case DsdFormat.DopS32LeftBe:
                return new DsdOutput.Dop { Carrier = DeviceSample.S32Be };
            case DsdFormat.Dop24In32Le:
                return new DsdOutput.Dop { Carrier = DeviceSample.S24In32Le };
            case DsdFormat.DopPacked24Le:
                return new DsdOutput.Dop { Carrier = DeviceSample.S24PackedLe };
            case DsdFormat.DopPacked24Be:
                return new DsdOutput.Dop { Carrier = DeviceSample.S24PackedBe };
            default:
                return null;
        }
    }

    /// <summary>
    /// The access a device support declares, as the protocol names it
    /// </summary>
    /// <param name="access">The access of the support</param>
    /// <returns>The protocol access, null when the support declares none</returns>
    private static DeviceAccess? SupportAccess(Access access)
    {
        return access switch
        {
            LuxHPA.Output.Access.Shared => DeviceAccess.Shared,
            LuxHPA.Output.Access.Exclusive => DeviceAccess.Exclusive,
            _ => null,
        };
    }

    #endregion
}
