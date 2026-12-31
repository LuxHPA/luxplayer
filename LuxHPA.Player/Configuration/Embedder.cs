// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// The volume of an embedding application, which owns it: the player applies the gain the application sets,
/// in its volume mode, as soon as it can, and keeps it whatever volume the music server asks for. Until the
/// application sets one, the player stays at the minimum. Gains are 16.16 fixed point, where
/// <see cref="ProtocolLimits.UnityGainQ16_16"/> is unity and zero mutes.
/// </summary>
/// <remarks>While the player follows the music server (<see cref="AppConfig.FollowsMusicServer"/>) the volume goes
/// both ways. The neutral volume the application reports reaches the music server as the volume of the player,
/// again at every connection: the LuxDSP server converts it to the curve of the music server. The volume the music
/// server asks for reaches the application, with its gains and its neutral volume, unless the LuxDSP server marks it
/// as the level reported. While the music server holds the output level fixed the player stays at the gain the
/// application sets inside the callback of the music server, unity when it sets none: a gain set later, or a level
/// reported, goes neither to the samples nor to the music server, and the application goes back through the callback at
/// once.</remarks>
public sealed class EmbedderVolume
{
    #region Static fields

    /// <summary>
    /// Unity on both channels
    /// </summary>
    private static readonly StereoGain s_unity = new StereoGain(FixedGain.Unity.Raw, FixedGain.Unity.Raw);

    #endregion

    #region Fields

    /// <summary>
    /// Guards the state below, shared by the application and the threads of the player
    /// </summary>
    private readonly Lock _gate = new Lock();

    /// <summary>
    /// Receives the left and right gain and the neutral volume the music server asks for
    /// </summary>
    private readonly Action<int, int, int, bool> _musicServer;

    /// <summary>
    /// The left and right gain of the application
    /// </summary>
    private StereoGain _gain;

    /// <summary>
    /// The application set a gain that the player has not taken yet
    /// </summary>
    private bool _pending;

    /// <summary>
    /// The latest neutral volume the application reported, with what the device holds, until it takes one of the
    /// music server
    /// </summary>
    private VolumeReport? _reported;

    /// <summary>
    /// The latest level reported still goes to the music server
    /// </summary>
    private bool _unsent;

    /// <summary>
    /// The music server holds the output level fixed, on this connection
    /// </summary>
    private bool _levelFixed;

    /// <summary>
    /// The application left the fixed output level of the music server: it goes back
    /// </summary>
    private bool _restore;

    /// <summary>
    /// The thread the application answers the music server on, null outside the callback
    /// </summary>
    private int? _answering;

    #endregion

    #region Constructor

    /// <summary>
    /// A volume whose application receives the left and right gain, the neutral volume, 0 to 100, and whether the
    /// music server holds the output level fixed, as the music server asks for them, in
    /// <paramref name="musicServer"/>, on a thread of the player, when the player follows the music server;
    /// <paramref name="musicServer"/> may set the gain, before it returns and on the same thread, which is the one
    /// the player holds at a fixed output level
    /// </summary>
    /// <param name="musicServer">Receives the left and right gain, the neutral volume and whether the output level is
    /// fixed, as the music server asks for them</param>
    public EmbedderVolume(Action<int, int, int, bool> musicServer)
    {
        ArgumentNullException.ThrowIfNull(musicServer);
        this._musicServer = musicServer;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Sets the gain of the application. While the music server holds the output level fixed the gain stays the one set
    /// inside the callback of the music server, and another brings the application back through that callback.
    /// </summary>
    /// <param name="left">The left gain, 16.16 fixed point</param>
    /// <param name="right">The right gain, 16.16 fixed point</param>
    public void Set(int left, int right)
    {
        StereoGain gain = new StereoGain(left, right);

        lock (this._gate)
        {
            // A key pressed on another thread during the callback is no answer
            if (this._levelFixed && this._answering != Environment.CurrentManagedThreadId)
                this._restore |= gain != this._gain;
            else
                this._gain = gain;
            this._pending = true;
        }
        Wakeup.Set();
    }

    /// <summary>
    /// Reports the level the application plays at as a neutral volume, 0 to <see cref="ProtocolLimits.MaxVolume"/>,
    /// where the application maps it onto its own scale; the music server takes it as the volume of the player while
    /// the player follows the music server, as a level the application chose. While the music server holds the output
    /// level fixed the level does not reach the music server, and the application goes back through the callback of the
    /// music server, unless it reports the top level at unity.
    /// </summary>
    /// <param name="volume">The neutral volume, 0 to 100</param>
    public void Report(int volume)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(volume);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volume, ProtocolLimits.MaxVolume);
        lock (this._gate)
        {
            if (this._levelFixed)
            {
                this._restore |= this._answering != Environment.CurrentManagedThreadId
                                 && (volume != ProtocolLimits.MaxVolume || this._gain != s_unity);
                Wakeup.Set();
                return;
            }
            this._reported = new VolumeReport(
                volume, new DeviceVolume.Steps { Left = volume, Right = volume, Minimum = 0, Maximum = ProtocolLimits.MaxVolume, Muted = false });
            this._unsent = true;
        }
        Wakeup.Set();
    }

    #endregion

    #region Internal methods

    /// <summary>
    /// Takes the gain the application set since the last call, after <see cref="Restore"/>
    /// </summary>
    /// <returns>The left and right gain, or null when the application set none</returns>
    internal StereoGain? Take()
    {
        this.Restore();
        lock (this._gate)
        {
            if (!this._pending)
                return null;
            this._pending = false;
            return this._gain;
        }
    }

    /// <summary>
    /// Brings the application back through the callback of the music server, on a thread of the player, when it left
    /// the output level the music server holds fixed
    /// </summary>
    internal void Restore()
    {
        bool back;
        lock (this._gate)
        {
            back = this._restore;
            this._restore = false;
        }
        if (back)
            this.Ask(s_unity, ProtocolLimits.MaxVolume, true);
    }

    /// <summary>
    /// Takes the latest level reported, once it is to go to the music server, and records it as sent
    /// </summary>
    /// <returns>The neutral volume to send with what the device holds, or null when there is none to send</returns>
    internal VolumeReport? TakeReport()
    {
        lock (this._gate)
        {
            if (!this._unsent)
                return null;
            this._unsent = false;
            return this._reported;
        }
    }

    /// <summary>
    /// A new connection to the server: the latest level reported goes to the server again
    /// </summary>
    internal void Connected()
    {
        lock (this._gate)
        {
            this._unsent = this._reported is not null;
            this._levelFixed = false;
            this._restore = false;
        }
    }

    /// <summary>
    /// The <paramref name="volume"/> the music server asks for: unity when the music server holds the output level
    /// fixed, which reaches the application whatever level it reported, and which the gain it answers with replaces.
    /// Otherwise the volume reaches the application unless the LuxDSP server marks it as the level reported.
    /// </summary>
    /// <param name="volume">The volume the music server asks for</param>
    internal void MusicServer(ControlMessage.Volume volume)
    {
        bool passes;
        lock (this._gate)
        {
            this._levelFixed = volume.Fixed;
            this._restore = false;
            if (volume.Fixed)
                this._gain = s_unity;
            passes = !volume.Reported;
            // The application takes the level of the music server: no level reported stands for it
            if (passes)
            {
                this._reported = null;
                this._unsent = false;
            }
        }
        if (passes)
            this.Ask(new StereoGain(volume.LeftGainQ16_16, volume.RightGainQ16_16), volume.NeutralVolume, volume.Fixed);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Asks the application for a volume of the music server in its callback, and takes the gain it sets there as its
    /// answer
    /// </summary>
    /// <param name="gain">The left and right gain</param>
    /// <param name="volume">The neutral volume</param>
    /// <param name="isFixed">Whether the music server holds the output level fixed</param>
    private void Ask(StereoGain gain, int volume, bool isFixed)
    {
        lock (this._gate)
            this._answering = Environment.CurrentManagedThreadId;
        try
        {
            this._musicServer(gain.Left, gain.Right, volume, isFixed);
        }
        finally
        {
            lock (this._gate)
                this._answering = null;
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// The gain of the application, which replaces the one the music server asks for
    /// </summary>
    internal StereoGain Gain
    {
        get
        {
            lock (this._gate)
                return this._gain;
        }
    }

    #endregion
}

/// <summary>
/// The playback of LMS as the player sees it from the commands of the server: playing after a start or a
/// resume, paused after a pause, stopped after a stop; unknown without a connection and until the first of
/// these commands on it
/// </summary>
public enum RemotePlayback
{
    /// <summary>
    /// No connection, or none of these commands on it yet
    /// </summary>
    Unknown,

    /// <summary>
    /// After a stop
    /// </summary>
    Stopped,

    /// <summary>
    /// After a start or a resume
    /// </summary>
    Playing,

    /// <summary>
    /// After a pause
    /// </summary>
    Paused,
}

/// <summary>
/// The remote of an embedding application: the buttons it presses reach LMS as IR codes of the remote, at the
/// clock of the player, through the LuxDSP server. LMS takes them without its web interface; a button acts on the
/// playback of LMS, which the application reads in <see cref="Playback"/>.
/// </summary>
public sealed class EmbedderRemote
{
    #region Fields

    /// <summary>
    /// Guards the state below, shared by the application and the threads of the player
    /// </summary>
    private readonly Lock _gate = new Lock();

    /// <summary>
    /// The IR codes pressed and not yet sent, oldest first
    /// </summary>
    private readonly Queue<uint> _pressed = new Queue<uint>();

    /// <summary>
    /// The playback of LMS, from the latest command of the server
    /// </summary>
    private RemotePlayback _playback = RemotePlayback.Unknown;

    /// <summary>
    /// Whether the player is connected to the LuxDSP server
    /// </summary>
    private bool _connected;

    #endregion

    #region Public methods

    /// <summary>
    /// Presses the button of IR code <paramref name="code"/>, which goes to LMS on the connection of the
    /// moment, at the clock of the moment it goes
    /// </summary>
    /// <param name="code">The IR code of the button</param>
    public void Press(uint code)
    {
        lock (this._gate)
            this._pressed.Enqueue(code);
        Wakeup.Set();
    }

    #endregion

    #region Internal methods

    /// <summary>
    /// Takes the oldest button pressed and not yet sent
    /// </summary>
    /// <returns>The IR code of the button, or null when none is waiting</returns>
    internal uint? TakePress()
    {
        lock (this._gate)
            return this._pressed.TryDequeue(out uint code) ? code : null;
    }

    /// <summary>
    /// Records the playback of LMS from the latest command of the server
    /// </summary>
    /// <param name="value">The playback the command implies</param>
    internal void SetPlayback(RemotePlayback value)
    {
        lock (this._gate)
            this._playback = value;
    }

    /// <summary>
    /// A connection to the LuxDSP server began, or ended with false: the playback is unknown until the server tells
    /// it, and no button pressed before goes
    /// </summary>
    /// <param name="isConnected">Whether the player is connected to the LuxDSP server</param>
    internal void Reset(bool isConnected)
    {
        lock (this._gate)
        {
            this._pressed.Clear();
            this._playback = RemotePlayback.Unknown;
            this._connected = isConnected;
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// The playback of LMS, from the latest command of the server
    /// </summary>
    public RemotePlayback Playback
    {
        get
        {
            lock (this._gate)
                return this._playback;
        }
    }

    /// <summary>
    /// Whether the player is connected to the LuxDSP server
    /// </summary>
    public bool Connected
    {
        get
        {
            lock (this._gate)
                return this._connected;
        }
    }

    #endregion
}

/// <summary>
/// The release of the output by an embedding application, which gives the device to others for a while: the
/// output closes as soon as playback is held, and opens again at the next control that plays, while the
/// connection to the LuxDSP server stays up and the server keeps its playback, a pause included
/// </summary>
public sealed class OutputRelease
{
    #region Fields

    /// <summary>
    /// Whether the output is released, read by the threads of the player
    /// </summary>
    private volatile bool _released;

    #endregion

    #region Public methods

    /// <summary>
    /// Releases the output, or takes it back with false
    /// </summary>
    /// <param name="value">True to release the output, false to take it back</param>
    public void Set(bool value)
    {
        this._released = value;
        Wakeup.Set();
    }

    #endregion

    #region Properties

    /// <summary>
    /// Whether the output is released
    /// </summary>
    public bool Released => this._released;

    #endregion
}

/// <summary>
/// A left and right gain, 16.16 fixed point
/// </summary>
/// <param name="Left">The left gain</param>
/// <param name="Right">The right gain</param>
internal readonly record struct StereoGain(int Left, int Right);

/// <summary>
/// A neutral volume the embedding application reported, with what it stands for as a device
/// </summary>
/// <param name="NeutralVolume">The neutral volume, 0 to <see cref="ProtocolLimits.MaxVolume"/></param>
/// <param name="Device">What the device holds</param>
internal readonly record struct VolumeReport(int NeutralVolume, DeviceVolume Device);
