// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;
using OutputConfig = LuxHPA.Protocol.Messages.OutputConfig;

namespace LuxHPA.Player.Configuration;

public sealed partial class AppConfig
{
    #region Internal methods

    /// <summary>
    /// A new configuration with the output the LuxDSP server gives and the local settings of this one: the log, the
    /// PID file, the server, the player id, <see cref="StdoutOnly"/> and the hooks. The rules are those of the
    /// backends: the units of the device buffer and period, the samples, the DSD outputs, the access and the fields
    /// each backend takes; then <see cref="Check"/>
    /// </summary>
    /// <param name="config">The output configuration of the server</param>
    /// <param name="error">Why the configuration does not apply, null when it does</param>
    /// <param name="message">The readable detail of <paramref name="error"/></param>
    /// <returns>The new configuration, null when it does not apply</returns>
    internal AppConfig? With(OutputConfig config, out ConfigError? error, out string? message)
    {
        AppConfig applied = new AppConfig
        {
            LogFile = this.LogFile,
            PidFile = this.PidFile,
            Logs = this.Logs,
            Middleware = this.Middleware,
            PlayerId = this.PlayerId,
            StdoutOnly = this.StdoutOnly,
            Cookie = this.Cookie,
            CertificateCheck = this.CertificateCheck,
            EmbedderVolume = this.EmbedderVolume,
            DeviceVolumeChanged = this.DeviceVolumeChanged,
            LogLevelChanged = this.LogLevelChanged,
            FollowsMusicServer = this.FollowsMusicServer,
            EmbedderRemote = this.EmbedderRemote,
            OutputRelease = this.OutputRelease,
            OpusDecoders = this.OpusDecoders,
        };

        error = ConfigError.InvalidValue;
        message = applied.Apply(config);
        if (message is null && applied.Check() is { } invalid)
            message = invalid.Message;
        if (message is null && !applied.Available())
        {
            error = ConfigError.BackendUnavailable;
            string backend = config.Device.Backend.Kind switch
            {
                OutputBackendKind.Alsa => "ALSA",
                OutputBackendKind.Oss => "OSS",
                OutputBackendKind.CoreAudio => "Core Audio",
                OutputBackendKind.Wasapi => "WASAPI",
                OutputBackendKind.Asio => "ASIO",
                OutputBackendKind.Stdout => "stdout",
                _ => config.Device.Backend.Provider ?? "external",
            };
            message = $"the {backend} output is not available in this player";
        }
        if (message is not null)
            return null;
        error = null;
        return applied;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Whether the output of this configuration plays in this player: stdout only with <c>--stdout</c>, which takes no
    /// other output, and a native backend when the build has it
    /// </summary>
    /// <returns>Whether the backend is available</returns>
    private bool Available()
    {
        if (this.Output == OutputTarget.Stdout || this.StdoutOnly)
            return this.Output == OutputTarget.Stdout && this.StdoutOnly;
        Backend backend = this.Output switch
        {
            OutputTarget.Alsa => Backend.Alsa,
            OutputTarget.Oss => Backend.Oss,
            OutputTarget.Wasapi => Backend.Wasapi,
            OutputTarget.Asio => Backend.Asio,
            _ => Backend.CoreAudio,
        };
        return NativeOutput.Backends.Contains(backend);
    }

    /// <summary>
    /// Sets the output of <paramref name="config"/> on this configuration
    /// </summary>
    /// <param name="config">The output configuration of the server</param>
    /// <returns>Why the configuration does not fit its backend, null when it does</returns>
    private string? Apply(OutputConfig config)
    {
        string? id = config.Device.Id;

        if (config.MaxRateHz is not null && config.RatesHz is not null)
            return "a highest rate and a list of rates exclude each other";
        if (config.Dsd is not null && config.Volume == VolumeControl.Software)
            return "DSD plays at full scale and needs hardware or fixed volume, not software";
        this.Volume = config.Volume switch
        {
            VolumeControl.Software => VolumeMode.Software,
            VolumeControl.Hardware => VolumeMode.Hardware,
            _ => VolumeMode.Fixed,
        };
        this.Access = config.Access == DeviceAccess.Exclusive ? Access.Exclusive : Access.Shared;
        this.Rates = config.MaxRateHz is { } max ? Configuration.Rates.UpTo(max) : config.RatesHz is { } list ? Configuration.Rates.Of(list) : null;
        this.OutputBytes = (config.OutputBufferKib ?? OutputDefaults.OutputBufferKib) * 1024UL;
        this.RateDelayMs = config.RateChangeDelayMs;
        this.DsdDelayMs = config.DsdSwitchDelayMs;
        this.IdleSeconds = config.IdleCloseSeconds ?? 0;
        this.Dop = config.Dsd is not null;
        if (config.Mixer is not null && config.Volume != VolumeControl.Hardware)
            return "a hardware volume control needs hardware volume";
        if (config.Device.Backend.Kind != OutputBackendKind.Alsa
            && (config.DevicePeriod is not null || config.Io is not null || config.AlsaDoubleOpen || config.AlsaPcmBridge
                || config.RealtimePriority is not null))
            return "the device period, the transfer, the ALSA workarounds and the real-time priority are ALSA settings";
        switch (config.Device.Backend.Kind)
        {
            case OutputBackendKind.Alsa:
                this.Output = OutputTarget.Alsa;
                this.Alsa.Device = id ?? "default";
                return this.ApplyAlsa(config);
            case OutputBackendKind.Oss:
                this.Output = OutputTarget.Oss;
                this.Oss.Device = id ?? "/dev/dsp";
                if (config.Mixer is not null || config.DeviceBuffer is { Unit: BufferRequestUnit.Frames })
                    return "OSS has no volume control setting and requires a device buffer in milliseconds";
                if (config.DeviceBuffer is { } ossBuffer)
                    this.Oss.BufferMs = ossBuffer.Value;
                if (config.PcmSample is { } ossSample)
                {
                    this.Oss.Pcm = ossSample switch
                    {
                        DeviceSample.S16Le => PcmFormat.S16Le,
                        DeviceSample.S24PackedLe => PcmFormat.S24PackedLe,
                        DeviceSample.S32Le => PcmFormat.S32Le,
                        _ => null,
                    };
                    if (this.Oss.Pcm is null)
                        return "OSS samples are s16_le, s24_packed_le or s32_le";
                }
                return config.Dsd is null or DsdChoice.Dop ? null : "OSS plays DSD as dop";
            case OutputBackendKind.CoreAudio:
                this.Output = OutputTarget.CoreAudio;
                this.CoreAudioDevice = id;
                if (config.Mixer is not null || config.DeviceBuffer is not null || config.PcmSample is not null)
                    return "Core Audio has no volume control, device buffer or sample settings";
                return config.Dsd is null or DsdChoice.Dop ? null : "Core Audio plays DSD as dop";
            case OutputBackendKind.Wasapi:
                this.Output = OutputTarget.Wasapi;
                this.Wasapi.Endpoint = id;
                if (config.Mixer is not null || config.DeviceBuffer is { Unit: BufferRequestUnit.Frames } or { Value: 0 })
                    return "WASAPI has no volume control setting and requires a device buffer of at least 1 ms";
                if (config.DeviceBuffer is { } latency)
                    this.Wasapi.LatencyMs = latency.Value;
                if (config.PcmSample is { } wasapiSample)
                {
                    this.Wasapi.Pcm = wasapiSample switch
                    {
                        DeviceSample.S16Le => PcmFormat.S16Le,
                        DeviceSample.S24PackedLe => PcmFormat.S24PackedLe,
                        DeviceSample.S32Le => PcmFormat.S32Le,
                        _ => null,
                    };
                    if (this.Wasapi.Pcm is null)
                        return "WASAPI samples are s16_le, s24_packed_le or s32_le";
                }
                if (config.Dsd is null)
                    return null;
                if (this.Access != Access.Exclusive)
                    return "WASAPI plays DSD only with exclusive access";
                if (config.Dsd is not (DsdChoice.Dop or DsdChoice.Dop24))
                    return "WASAPI plays DSD as dop or dop24";
                this.Wasapi.Dop = config.Dsd == DsdChoice.Dop ? DsdFormat.DopS32LeftLe : DsdFormat.DopPacked24Le;
                return null;
            case OutputBackendKind.Asio:
                this.Output = OutputTarget.Asio;
                if (id is null)
                    return "ASIO plays on a driver, which has no system default";
                this.Asio.Clsid = id;
                this.Asio.VolumeEndpoint = config.Mixer is { } endpoint ? endpoint.Id ?? endpoint.Name : null;
                if (this.Access == Access.Exclusive || config.PcmSample is not null
                    || config.DeviceBuffer is { Unit: BufferRequestUnit.Frames } or { Value: 0 or > uint.MaxValue / 1_000 })
                    return "ASIO has no exclusive access or sample settings and requires a device buffer of 1 ms to 4294967 ms";
                if (config.DeviceBuffer is { } asioLatency)
                    this.Asio.LatencyMs = asioLatency.Value;
                if (config.Dsd is not (null or DsdChoice.Dop or DsdChoice.Native))
                    return "ASIO plays DSD as dop or native";
                // The driver takes eight DSD bits per byte; the player packs them in 32-bit words
                this.Asio.DsdMode = config.Dsd == DsdChoice.Native ? BitstreamMode.Native32 : BitstreamMode.Dop;
                return null;
            default:
                this.Output = OutputTarget.Stdout;
                if (this.Access == Access.Exclusive || config.Mixer is not null || config.DeviceBuffer is not null)
                    return "stdout has no access, volume control or device buffer settings";
                if (config.PcmSample is { } stdoutSample)
                {
                    PcmFormat? format = stdoutSample switch
                    {
                        DeviceSample.S16Le => PcmFormat.S16Le,
                        DeviceSample.S24PackedLe => PcmFormat.S24PackedLe,
                        DeviceSample.S32Le => PcmFormat.S32Le,
                        _ => null,
                    };
                    if (format is not { } stdoutFormat)
                        return "stdout samples are s16_le, s24_packed_le or s32_le";
                    this.Stdout.Format = stdoutFormat;
                }
                BitstreamMode? mode = config.Dsd switch
                {
                    null or DsdChoice.Dop => BitstreamMode.Dop,
                    DsdChoice.U8 => BitstreamMode.Native8,
                    DsdChoice.U16le => BitstreamMode.Native16,
                    DsdChoice.U32le => BitstreamMode.Native32,
                    _ => null,
                };
                if (mode is not { } stdoutMode)
                    return "stdout plays DSD as dop, u8, u16le or u32le";
                this.Stdout.DsdMode = stdoutMode;
                return null;
        }
    }

    /// <summary>
    /// Sets the ALSA settings of <paramref name="config"/>
    /// </summary>
    /// <param name="config">The output configuration of the server</param>
    /// <returns>Why the configuration does not fit ALSA, null when it does</returns>
    private string? ApplyAlsa(OutputConfig config)
    {
        AlsaSettings alsa = this.Alsa;

        if (config.Mixer is { } mixer)
            alsa.Mixer = new AlsaMixer(mixer.Name, mixer.Index ?? 0);
        if (config.DeviceBuffer is { } buffer)
        {
            alsa.BufferMs = buffer.Unit == BufferRequestUnit.Milliseconds ? buffer.Value : 0;
            alsa.BufferFrames = buffer.Unit == BufferRequestUnit.Frames ? buffer.Value : 0;
        }
        if (config.DevicePeriod is { } period)
        {
            alsa.PeriodCount = period.Unit == PeriodRequestUnit.Count ? period.Value : 0;
            alsa.PeriodFrames = period.Unit == PeriodRequestUnit.Frames ? period.Value : 0;
        }
        if (config.PcmSample is { } sample)
        {
            alsa.Pcm = sample switch
            {
                DeviceSample.S16Le => PcmFormat.S16Le,
                DeviceSample.S24In32Le => PcmFormat.S24In32Le,
                DeviceSample.S24PackedLe => PcmFormat.S24PackedLe,
                DeviceSample.S32Le => PcmFormat.S32Le,
                _ => null,
            };
            if (alsa.Pcm is null)
                return "ALSA samples are s16_le, s24_in32_le, s24_packed_le or s32_le";
        }
        alsa.Io = config.Io switch
        {
            OutputIo.ReadWrite => AlsaIo.Rw,
            OutputIo.MemoryMapped => AlsaIo.Mmap,
            _ => AlsaIo.Auto,
        };
        alsa.Flags = (config.AlsaDoubleOpen ? AlsaFlags.DoubleOpen : AlsaFlags.None)
                     | (config.AlsaPcmBridge ? AlsaFlags.PcmBridge : AlsaFlags.None);
        if (config.RealtimePriority is { } priority)
        {
            if (!OperatingSystem.IsLinux() || priority < 1 || priority > 99)
                return "the real-time priority is 1..99, on Linux";
            alsa.Priority = priority;
        }
        alsa.NativeDsd = config.Dsd == DsdChoice.Native;
        alsa.Bitstream = config.Dsd switch
        {
            DsdChoice.Dop24 => DsdFormat.Dop24In32Le,
            DsdChoice.Dop24_3 => DsdFormat.DopPacked24Le,
            DsdChoice.U8 => DsdFormat.U8,
            DsdChoice.U16le => DsdFormat.U16Le,
            DsdChoice.U16be => DsdFormat.U16Be,
            DsdChoice.U32le => DsdFormat.U32Le,
            DsdChoice.U32be => DsdFormat.U32Be,
            DsdChoice.Native => null,
            _ => DsdFormat.DopS32LeftLe,
        };
        return null;
    }

    #endregion
}
