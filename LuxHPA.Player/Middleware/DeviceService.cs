// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.App;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Outputs;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;
using System.Collections.Concurrent;
using LogLevel = LuxHPA.Output.LogLevel;
using OutputConfig = LuxHPA.Protocol.Messages.OutputConfig;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// What a job of the <see cref="DeviceService"/> gives the control loop
/// </summary>
internal abstract record DeviceOutcome;

/// <summary>
/// The answer to a request of the server, for the session that asked
/// </summary>
/// <param name="Session">The session of the request</param>
/// <param name="Message">The answer</param>
internal sealed record DeviceReply(SessionId Session, ControlMessage Message) : DeviceOutcome;

/// <summary>
/// An output configuration of the server checked on the device: with <see cref="ConfigResult.Applied"/> the
/// configuration of the player and what it declares with it
/// </summary>
/// <param name="Session">The session of the request, null for the search of a device that went missing</param>
/// <param name="RequestId">The request, null for the search of a device that went missing</param>
/// <param name="Output">The output configuration of the server</param>
/// <param name="Config">The configuration of the player, with <see cref="ConfigResult.Applied"/>, with
/// <see cref="ConfigResult.DeviceAbsent"/>, and with <see cref="ConfigResult.Rejected"/> for a configuration saved on
/// the server whose device did not read, which the player tries again</param>
/// <param name="Declared">What the player declares, with <see cref="ConfigResult.Applied"/></param>
/// <param name="Result">The outcome</param>
/// <param name="Code">Why the configuration does not apply, null with <see cref="ConfigResult.Applied"/></param>
/// <param name="Message">The readable detail of <paramref name="Code"/></param>
internal sealed record OutputCheck(
    SessionId? Session, WireU64? RequestId, OutputConfig Output, AppConfig? Config, Declared? Declared, ConfigResult Result,
    ConfigError? Code, string? Message) : DeviceOutcome;

/// <summary>
/// The list, the reads and the checks of the devices, on a thread of their own: they are blocking native calls, and a
/// read of ALSA opens the PCM, so the control loop and the epoch that plays do not wait for them. Each outcome wakes
/// the control loop, which takes it at its next turn
/// </summary>
internal sealed class DeviceService : IDisposable
{
    #region Static fields

    /// <summary>The native backends as the protocol names them</summary>
    private static readonly (Backend Native, OutputBackend Wire)[] s_backends =
    [
        (Backend.Alsa, OutputBackend.Alsa), (Backend.CoreAudio, OutputBackend.CoreAudio), (Backend.Oss, OutputBackend.Oss),
        (Backend.Wasapi, OutputBackend.Wasapi), (Backend.Asio, OutputBackend.Asio),
    ];

    /// <summary>
    /// The second read of the backends whose read follows the access and DSD of the configuration: Core Audio and
    /// WASAPI read exclusive access with DoP, which opens the device for DoP at each rate; ASIO reads native DSD,
    /// which gives the DSD bit rates of its driver
    /// </summary>
    private static readonly Dictionary<OutputBackendKind, (DeviceAccess Access, DsdChoice Dsd)> s_secondReads = new()
    {
        [OutputBackendKind.CoreAudio] = (DeviceAccess.Exclusive, DsdChoice.Dop),
        [OutputBackendKind.Wasapi] = (DeviceAccess.Exclusive, DsdChoice.Dop),
        [OutputBackendKind.Asio] = (DeviceAccess.Shared, DsdChoice.Native),
    };

    #endregion

    #region Fields

    /// <summary>The jobs waiting for the thread</summary>
    private readonly BlockingCollection<Func<DeviceOutcome>> _jobs = new BlockingCollection<Func<DeviceOutcome>>();

    /// <summary>The outcomes waiting for the control loop</summary>
    private readonly ConcurrentQueue<DeviceOutcome> _outcomes = new ConcurrentQueue<DeviceOutcome>();

    /// <summary>The devices</summary>
    private readonly IOutputDevices _devices;

    /// <summary>The jobs given whose outcome the control loop has not taken; its thread alone uses it</summary>
    private int _pending;

    /// <summary>The thread of the jobs</summary>
    private readonly Thread _thread;

    #endregion

    #region Constructor

    /// <summary>
    /// Starts the thread of the jobs
    /// </summary>
    /// <param name="devices">The devices</param>
    public DeviceService(IOutputDevices devices)
    {
        this._devices = devices;
        this._thread = new Thread(this.Body) { Name = "devices" };
        this._thread.Start();
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Lists the devices for <c>list_devices</c>
    /// </summary>
    /// <param name="session">The session of the request</param>
    /// <param name="requestId">The request</param>
    public void List(SessionId session, WireU64 requestId)
    {
        this.Add(() => new DeviceReply(session, this.Devices(session, requestId)));
    }

    /// <summary>
    /// Reads a device for <c>query_device</c>
    /// </summary>
    /// <param name="session">The session of the request</param>
    /// <param name="requestId">The request</param>
    /// <param name="device">The device</param>
    /// <param name="local">The configuration of the player, for its local settings</param>
    /// <param name="open">The last read of the device when its output is open, which a new read would not get
    /// past its exclusive access</param>
    public void Query(SessionId session, WireU64 requestId, DeviceRef device, AppConfig local, DeviceQuery? open)
    {
        this.Add(() => new DeviceReply(session, this.Queried(session, requestId, device, local, open)));
    }

    /// <summary>
    /// Checks the output configuration of <c>set_output_config</c>
    /// </summary>
    /// <param name="session">The session of the request</param>
    /// <param name="requestId">The request</param>
    /// <param name="output">The output configuration of the server</param>
    /// <param name="local">The configuration of the player, for its local settings</param>
    /// <param name="start">Whether the player has no output yet: a missing device is then absent, not refused</param>
    /// <param name="saved">Whether the configuration is the one saved on the server: when its device does not read, the
    /// refusal carries the configuration of the player</param>
    /// <param name="open">The last read of the device when its output is open</param>
    public void Check(
        SessionId session, WireU64 requestId, OutputConfig output, AppConfig local, bool start, bool saved, DeviceQuery? open)
    {
        this.Add(() =>
        {
            if (local.With(output, out ConfigError? code, out string? message) is not { } config)
                return new OutputCheck(session, requestId, output, null, null, ConfigResult.Rejected, code, message);
            return this.Read(session, requestId, output, config, start, saved, open);
        });
    }

    /// <summary>
    /// Looks again for the device of a configuration whose device is missing or did not read
    /// </summary>
    /// <param name="output">The output configuration of the server</param>
    /// <param name="config">The configuration of the player it gave</param>
    public void Search(OutputConfig output, AppConfig config)
    {
        this.Add(() => this.Read(null, null, output, config, true, true, null));
    }

    /// <summary>
    /// The next outcome, null when none is ready
    /// </summary>
    /// <returns>The outcome</returns>
    public DeviceOutcome? Take()
    {
        if (!this._outcomes.TryDequeue(out DeviceOutcome? outcome))
            return null;
        this._pending--;
        return outcome;
    }

    /// <summary>
    /// Whether <paramref name="device"/> is in the list of the devices of this build. A list that does not read has
    /// none
    /// </summary>
    /// <param name="device">The device, with its id</param>
    /// <returns>Whether the device is listed</returns>
    public bool Listed(DeviceRef device)
    {
        IReadOnlyList<Device> devices;

        try
        {
            devices = this._devices.List();
        }
        catch (OutputException failed)
        {
            Log.Write(LogComponent.Output, LogLevel.Warn, $"device list: {failed.Message}");
            return false;
        }
        return devices.Any(listed => Wire(listed.Backend) is { } backend && backend.Kind == device.Backend.Kind
                                     && Actions.SameId(listed.Id, device.Id!));
    }

    /// <summary>
    /// The protocol name of a native backend
    /// </summary>
    /// <param name="backend">The backend</param>
    /// <returns>The protocol backend, null for one the protocol does not list</returns>
    public static OutputBackend? Wire(Backend backend)
    {
        foreach ((Backend native, OutputBackend wire) in s_backends)
        {
            if (native == backend)
                return wire;
        }
        return null;
    }

    /// <summary>
    /// Ends the thread once the jobs given are done
    /// </summary>
    public void Dispose()
    {
        this._jobs.CompleteAdding();
        this._thread.Join();
        this._jobs.Dispose();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Gives the thread a job
    /// </summary>
    /// <param name="job">The job</param>
    private void Add(Func<DeviceOutcome> job)
    {
        this._pending++;
        this._jobs.Add(job);
    }

    /// <summary>
    /// Runs the jobs in order, until <see cref="Dispose"/>
    /// </summary>
    private void Body()
    {
        foreach (Func<DeviceOutcome> job in this._jobs.GetConsumingEnumerable())
        {
            this._outcomes.Enqueue(job());
            Wakeup.Set();
        }
    }

    /// <summary>
    /// The devices of this build, in the order of <c>-l</c>, as many as fit a control message, each with the volume
    /// controls hardware volume can take
    /// </summary>
    /// <param name="session">The session of the request</param>
    /// <param name="requestId">The request</param>
    /// <returns>The answer</returns>
    private ControlMessage.Devices Devices(SessionId session, WireU64 requestId)
    {
        List<ListedDevice> listed = new List<ListedDevice>();
        Dictionary<string, IReadOnlyList<MixerControl>> cards = new Dictionary<string, IReadOnlyList<MixerControl>>();
        IReadOnlyList<Device> devices;
        string? error = null;
        int bytes = 0;

        try
        {
            devices = this._devices.List();
        }
        catch (OutputException failed)
        {
            error = Info.Text(failed.Message) ?? "the device list did not read";
            devices = [];
        }
        foreach (Device device in devices)
        {
            List<MixerChoice> mixers = new List<MixerChoice>();
            ListedDevice entry;

            if (Wire(device.Backend) is not { } backend || Info.Text(device.Id) != device.Id)
            {
                Log.Write(LogComponent.Output, LogLevel.Debug, $"device {device.Id} left out of the list: its id does not fit the protocol");
                continue;
            }
            foreach (MixerControl control in Controls(device.Backend, device.Id, cards))
            {
                if (mixers.Count == ProtocolLimits.MaxDeviceMixers || Info.Text(control.Name) != control.Name
                    || (control.Id is { } id && Info.Text(id) != id))
                    continue;
                mixers.Add(device.Backend == Backend.Asio
                    ? new MixerChoice { Name = control.Name, Id = control.Id }
                    : new MixerChoice { Name = control.Name, Index = control.Index });
            }
            entry = new ListedDevice
            {
                Backend = backend,
                Id = device.Id,
                Name = Info.Text(device.Name) ?? device.Id,
                // The first line of the ALSA description is the readable name of the card
                Description = device.Description is { } description ? Info.Text(description.Split('\n')[0]) : null,
                Mixers = [.. mixers],
            };
            if (listed.Count == ProtocolLimits.MaxListedDevices || bytes + entry.ListBytes > ProtocolLimits.MaxDeviceList)
            {
                Log.Write(LogComponent.Output, LogLevel.Warn,
                    $"device list: {listed.Count} of {devices.Count} devices fit a control message, the rest is left out");
                break;
            }
            bytes += entry.ListBytes;
            listed.Add(entry);
        }
        Log.Write(LogComponent.Middleware, LogLevel.Debug, $"devices: {listed.Count} listed{(error is null ? "" : $", {error}")}");
        return new ControlMessage.Devices
        {
            Session = session,
            RequestId = requestId,
            Backends = [.. NativeOutput.Backends.Select(Wire).OfType<OutputBackend>()],
            Listed = [.. listed],
            Error = error,
        };
    }

    /// <summary>
    /// What a device takes, read with the defaults of its backend and, where the read follows the access and DSD, read
    /// again with those of <see cref="s_secondReads"/>; and whether it has the control hardware volume would use
    /// </summary>
    /// <param name="session">The session of the request</param>
    /// <param name="requestId">The request</param>
    /// <param name="device">The device</param>
    /// <param name="local">The configuration of the player, for its local settings</param>
    /// <param name="open">The last read of the device when its output is open</param>
    /// <returns>The answer</returns>
    private ControlMessage.DeviceQueried Queried(
        SessionId session, WireU64 requestId, DeviceRef device, AppConfig local, DeviceQuery? open)
    {
        OutputConfig probe = new OutputConfig
        {
            Device = device, Volume = VolumeControl.Software, Access = DeviceAccess.Shared, AlsaDoubleOpen = false,
            AlsaPcmBridge = false, RateChangeDelayMs = 0, DsdSwitchDelayMs = 0,
        };
        ControlMessage.DeviceQueried answer = new ControlMessage.DeviceQueried
        {
            Session = session, RequestId = requestId, Device = device, HardwareVolume = false,
        };
        EndpointError? failure = null;
        DeviceQuery? query = null;

        if (local.With(probe, out _, out string? refused) is not { } config)
            return answer with { Error = refused };
        if (device.Backend.Kind != OutputBackendKind.Stdout)
        {
            if (device.Id is not null && !this.Listed(device))
                return answer with { Error = $"device {device.Id} is not connected" };
            if (open is { } kept)
            {
                query = Endpoints.Adopt(config, kept);
            }
            else
            {
                failure = Endpoints.QueryDevice(this._devices, config, out query);
                if (failure is { } firstFailure)
                    Log.Write(LogComponent.Output, LogLevel.Warn,
                        $"device {device.Id ?? "default"}: the {probe.Access.ToString().ToLowerInvariant()} read failed: {firstFailure}");
                // The supports of the second read that the first lacks join it; when the second read fails, the first
                // stands alone
                if (failure is null && s_secondReads.TryGetValue(device.Backend.Kind, out (DeviceAccess Access, DsdChoice Dsd) second)
                    && local.With(probe with { Volume = VolumeControl.Fixed, Access = second.Access, Dsd = second.Dsd }, out _, out _)
                        is { } wider)
                {
                    DeviceQuery first = query!;

                    if (Endpoints.QueryDevice(this._devices, wider, out DeviceQuery? more) is { } secondFailure)
                        Log.Write(LogComponent.Output, LogLevel.Warn,
                            $"device {device.Id ?? "default"}: the {second.Access.ToString().ToLowerInvariant()} read with DSD {second.Dsd.ToString().ToLowerInvariant()} failed, the {probe.Access.ToString().ToLowerInvariant()} read stands: {secondFailure}");
                    else
                        query = first with
                        {
                            Supports =
                            [
                                .. first.Supports, .. more!.Supports.Where(support => !first.Supports.Any(taken =>
                                    taken.Kind == support.Kind && taken.Format == support.Format && taken.Access == support.Access)),
                            ],
                        };
                }
            }
        }
        return answer with
        {
            Capabilities = Info.Device(config, failure, query).Capabilities,
            HardwareVolume = device.Backend.Kind is OutputBackendKind.Alsa or OutputBackendKind.Asio
                ? Controls(config.Output == OutputTarget.Alsa ? Backend.Alsa : Backend.Asio,
                    config.Output == OutputTarget.Alsa ? config.Alsa.Device : config.Asio.Clsid, null).Count > 0
                : query?.HardwareVolume == true,
            Error = failure is { } error ? Info.Text(error.ToString()) : null,
        };
    }

    /// <summary>
    /// Checks <paramref name="config"/> on its device: the device must be listed, its volume control among those of
    /// the device, and its read must give formats. Nothing opens the output
    /// </summary>
    /// <param name="session">The session of the request, null for a search</param>
    /// <param name="requestId">The request, null for a search</param>
    /// <param name="output">The output configuration of the server</param>
    /// <param name="config">The configuration of the player it gives</param>
    /// <param name="start">Whether the player has no output yet: a device that is not listed, or a system default
    /// that does not read, is then absent</param>
    /// <param name="saved">Whether the configuration is saved on the server: the refusal of a device that does not read
    /// then carries <paramref name="config"/></param>
    /// <param name="open">The last read of the device when its output is open</param>
    /// <returns>The outcome</returns>
    private OutputCheck Read(
        SessionId? session, WireU64? requestId, OutputConfig output, AppConfig config, bool start, bool saved, DeviceQuery? open)
    {
        bool stdout = output.Device.Backend.Kind == OutputBackendKind.Stdout;
        EndpointError? failure = null;
        DeviceQuery? query = null;
        Capabilities capabilities;
        Selection selection;

        if (!stdout && output.Device.Id is { } id && !this.Listed(output.Device))
            return Missing($"device {id} is not connected");
        if (output.Mixer is { } mixer && config.Output is OutputTarget.Alsa or OutputTarget.Asio)
        {
            IReadOnlyList<MixerControl> controls = config.Output == OutputTarget.Alsa
                ? Controls(Backend.Alsa, config.Alsa.Device, null)
                : Controls(Backend.Asio, config.Asio.Clsid, null);

            if (!controls.Any(control => mixer.Id is { } endpoint
                    ? control.Id is { } listed && Actions.SameId(listed, endpoint)
                    : control.Name == mixer.Name && control.Index == (mixer.Index ?? 0)))
                return Rejected(ConfigError.MixerAbsent, $"the device has no volume control {mixer.Id ?? mixer.Name}");
        }
        if (!stdout)
        {
            if (open is { } kept)
                query = Endpoints.Adopt(config, kept);
            else
                failure = Endpoints.QueryDevice(this._devices, config, out query);
            if (failure is { } unread)
                return start && output.Device.Id is null
                    ? Missing(unread.ToString())
                    : Rejected(ConfigError.DeviceUnreadable, unread.ToString()) with { Config = saved ? config : null };
        }
        if (Selection.Create(config, failure, query, out selection) is { } unselected)
            return Rejected(unselected.Kind == EndpointErrorKind.NoRate ? ConfigError.NoFormats : ConfigError.DeviceUnreadable,
                unselected.ToString());
        if (Client.Advertise(config, selection, out capabilities) is { } invalid)
            return Rejected(ConfigError.NoFormats, invalid);
        return new OutputCheck(session, requestId, output, config,
            new Declared(capabilities, Info.PlayerInfo(config, failure, query), selection) { Query = query },
            ConfigResult.Applied, null, null);

        OutputCheck Missing(string message)
        {
            OutputCheck rejected = Rejected(ConfigError.DeviceUnreadable, message);

            return start ? rejected with { Config = config, Result = ConfigResult.DeviceAbsent } : rejected;
        }

        OutputCheck Rejected(ConfigError code, string message) =>
            new OutputCheck(session, requestId, output, null, null, ConfigResult.Rejected, code, Info.Text(message) ?? code.ToString());
    }

    /// <summary>
    /// The volume controls of a device: the ALSA controls of the card of a PCM, or the WASAPI endpoints with a
    /// hardware volume of the DAC of an ASIO driver; none for the other backends or a device whose controls do not read
    /// </summary>
    /// <param name="backend">The backend of the device</param>
    /// <param name="device">The id of the device</param>
    /// <param name="cards">The controls already read for each ALSA card, null to read them</param>
    /// <returns>The controls</returns>
    private static IReadOnlyList<MixerControl> Controls(
        Backend backend, string device, Dictionary<string, IReadOnlyList<MixerControl>>? cards)
    {
        string control = backend == Backend.Alsa ? Actions.AlsaControl(device) : device;
        IReadOnlyList<MixerControl> controls;

        if (backend is not (Backend.Alsa or Backend.Asio))
            return [];
        if (cards is not null && cards.TryGetValue(control, out IReadOnlyList<MixerControl>? known))
            return known;
        try
        {
            controls = NativeOutput.Mixers(new LuxHPA.Output.OutputConfig { Backend = backend, Device = control });
        }
        catch (OutputException failed)
        {
            Log.Write(LogComponent.Output, LogLevel.Debug, $"volume controls of {control}: {failed.Message}");
            controls = [];
        }
        cards?.Add(control, controls);
        return controls;
    }

    #endregion

    #region Properties

    /// <summary>
    /// Whether a job is under way, or its outcome waits for the control loop
    /// </summary>
    public bool Busy => this._pending > 0;

    #endregion
}
