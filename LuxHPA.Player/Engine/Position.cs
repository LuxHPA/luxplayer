// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// Output frames <c>Start..End</c> that played content from <see cref="Position"/> on.
/// Each output frame advances content by <see cref="Quantum"/> units, <see cref="Valid"/> units
/// at most in total; silence has a zero quantum. An interval with <see cref="Valid"/> below frames
/// times quantum is capped.
/// </summary>
/// <param name="Start">First output frame, exclusive</param>
/// <param name="End">Last output frame, inclusive</param>
/// <param name="Position">Content position at <paramref name="Start"/></param>
/// <param name="ContentEnd">Content position at <paramref name="End"/></param>
/// <param name="Quantum">Content units per output frame</param>
/// <param name="Valid">Content units the interval covers at most</param>
internal readonly record struct Interval(
    ulong Start, ulong End, MappedPosition Position, ContentPosition ContentEnd, ulong Quantum, ulong Valid);

/// <summary>
/// Ring of intervals, oldest first; when full, appending drops the oldest
/// </summary>
internal sealed class History
{
    #region Fields

    /// <summary>
    /// The ring's rows
    /// </summary>
    private readonly Interval?[] _records;

    /// <summary>
    /// Row of the oldest interval
    /// </summary>
    private int _head;

    #endregion

    #region Constructor

    /// <summary>
    /// An empty ring of <paramref name="capacity"/> intervals
    /// </summary>
    private History(int capacity) => this._records = new Interval?[capacity];

    #endregion

    #region Public methods

    /// <summary>
    /// A history of <paramref name="capacity"/> intervals; fails on zero or a capacity
    /// an array cannot hold
    /// </summary>
    public static RenderError? Create(RecordCount capacity, out History history)
    {
        history = null!;
        if (capacity.Value > int.MaxValue)
            return RenderError.Arithmetic;
        if (capacity.Value == 0)
            return RenderError.ZeroRequest;
        if (capacity.Value > (ulong)Array.MaxLength)
            return RenderError.Arithmetic;
        history = new History((int)capacity.Value);
        return null;
    }

    /// <summary>
    /// Drops every interval
    /// </summary>
    public void Clear()
    {
        this._head = 0;
        this.Length = 0;
    }

    /// <summary>
    /// The interval at <paramref name="logical"/>, oldest first
    /// </summary>
    public Interval Get(int logical) => this._records[this.Index(logical)] ?? throw new InvalidOperationException("live interval");

    /// <summary>
    /// Drops the oldest interval
    /// </summary>
    public void Pop()
    {
        this._head = this.Index(1);
        this.Length--;
    }

    /// <summary>
    /// Appends <paramref name="interval"/>, merging it into an uncapped tail it
    /// continues
    /// </summary>
    public void Append(Interval interval)
    {
        if (this.Length != 0)
        {
            int index = this.Index(this.Length - 1);
            Interval tail = this._records[index] ?? throw new InvalidOperationException("tail interval");
            MappedPosition continuation = tail.Position with { Content = tail.ContentEnd };
            // Merge only into an uncapped tail: extending a capped one would move earlier
            // lookups. Silence has zero quantum and valid, so it merges and holds position.
            if (tail.End == interval.Start && continuation == interval.Position && tail.Quantum == interval.Quantum
                && (UInt128)(tail.End - tail.Start) * tail.Quantum == tail.Valid
                && tail.Valid <= ulong.MaxValue - interval.Valid)
            {
                this._records[index] = tail with
                {
                    End = interval.End, ContentEnd = interval.ContentEnd, Valid = tail.Valid + interval.Valid,
                };
                return;
            }
        }
        if (this.Length == this._records.Length)
            this.Pop();
        this._records[this.Index(this.Length)] = interval;
        this.Length++;
    }

    /// <summary>
    /// Output frames the history covers; null when it is empty
    /// </summary>
    public HistoryCoverage? Coverage()
    {
        if (this.Length == 0)
            return null;
        OutputBinding binding = this.Get(0).Position.Binding;
        return new HistoryCoverage(binding.Endpoint, binding, binding.Frames(this.Get(0).Start), binding.Frames(this.Get(this.Length - 1).End));
    }

    /// <summary>
    /// Content position of output frame <paramref name="point"/>, or why it lies outside
    /// the history
    /// </summary>
    public PositionLookup Lookup(ulong point)
    {
        int low = 0;
        int high = this.Length;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (this.Get(mid).End < point)
                low = mid + 1;
            else
                high = mid;
        }
        if (low == this.Length)
            return PositionLookup.Unknown(PositionUnknown.OutsideCoverage);
        Interval interval = this.Get(low);
        if (point <= interval.Start)
            return PositionLookup.Unknown(PositionUnknown.OutsideCoverage);
        MappedPosition position = interval.Position;
        // Multiply in 128 bits so merged intervals cannot overflow; capping at `Valid` brings
        // the result back within the 64-bit range checked at append
        ulong advance = (ulong)UInt128.Min((UInt128)(point - interval.Start) * interval.Quantum, interval.Valid);
        ContentPosition content = position.Content.Unit switch
        {
            ContentUnit.Pcm => ContentPosition.Pcm(new PcmFrames(position.Content.Count + advance)),
            ContentUnit.Dsd => ContentPosition.Dsd(new DsdBits(position.Content.Count + advance)),
            _ => ContentPosition.Unannounced,
        };
        return PositionLookup.Known(position with { Content = content });
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Physical row of the <paramref name="logical"/>-th interval from the oldest
    /// </summary>
    private int Index(int logical) => (this._head + logical) % this._records.Length;

    #endregion

    #region Properties

    /// <summary>
    /// Intervals held
    /// </summary>
    public int Length { get; private set; }

    #endregion
}

/// <summary>
/// Content that output frames advance
/// </summary>
/// <param name="Amount">The advance, in DSD bits or PCM frames</param>
/// <param name="Dsd">The advance is in DSD bits</param>
internal readonly record struct ContentAdvance(ulong Amount, bool Dsd);

/// <summary>
/// Committed position of a timeline and its latest clock observation. The
/// <c>Preview*</c> methods compute the next snapshot without changing anything;
/// <see cref="Accept"/> commits it.
/// </summary>
internal sealed class Position
{
    #region Fields

    /// <summary>
    /// Intervals of committed output, to look up presented frames
    /// </summary>
    private readonly History _history;

    /// <summary>
    /// The last accepted clock observation with the snapshot it was taken against
    /// </summary>
    private ClockSnapshot? _clock;

    /// <summary>
    /// The last accepted clock observation, kept across rebinds to order the next ones
    /// </summary>
    private ClockObservation? _lastInput;

    /// <summary>
    /// Last presented output frame accepted, which later observations cannot go below
    /// </summary>
    private ulong? _lastPresented;

    /// <summary>
    /// Last presented output frame, below which history intervals can retire
    /// </summary>
    private ulong? _watermark;

    #endregion

    #region Constructor

    /// <summary>
    /// A position at the start of <paramref name="playback"/> on
    /// <paramref name="endpoint"/>, unbound, over <paramref name="history"/>, which it
    /// clears
    /// </summary>
    public Position(PlaybackEpoch playback, EndpointEpoch endpoint, History history)
    {
        history.Clear();
        this.Snapshot = new PositionSnapshot(
            playback, endpoint, null, ContentPosition.Unannounced, null, OutputFrames.Pcm(new PcmFrames(0)), null);
        this._history = history;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Binds the output; the accepted count keeps its value in the binding's
    /// unit
    /// </summary>
    public void Bind(OutputBinding binding) =>
        this.Snapshot = this.Snapshot with { Binding = binding, AcceptedTransport = binding.Frames(this.Snapshot.AcceptedTransport.Count) };

    /// <summary>
    /// Starts <paramref name="descriptor"/> at the current transport position
    /// </summary>
    public void Boundary(StreamSegmentDescriptor descriptor, MonotonicTime? now)
    {
        OutputBinding binding = this.Snapshot.Binding ?? throw new InvalidOperationException("bound boundary");
        this.Snapshot = this.Snapshot with
        {
            Segment = descriptor,
            Content = descriptor.IsDsd ? ContentPosition.Dsd(new DsdBits(0)) : ContentPosition.Pcm(new PcmFrames(0)),
            Boundary = new BoundaryStamp(
                this.Snapshot.Playback, this.Snapshot.Endpoint, descriptor.Id, new OutputPosition(binding, this.Snapshot.AcceptedTransport),
                now),
        };
    }

    /// <summary>
    /// The snapshot after <paramref name="frames"/> more PCM frames, content or
    /// silence
    /// </summary>
    public CommitError? Preview(PcmFrames frames, bool content, out PositionSnapshot next) =>
        this.PreviewAudio(frames.Value, content ? new ContentAdvance(frames.Value, false) : null, out next);

    /// <summary>
    /// The snapshot after <paramref name="frames"/> more output frames that advance
    /// content by the given amount, in DSD bits or PCM frames, if any
    /// </summary>
    public CommitError? PreviewAudio(ulong frames, ContentAdvance? content, out PositionSnapshot next)
    {
        next = this.Snapshot;
        if (next.Binding is not { } binding)
            return CommitError.Binding;
        if (next.AcceptedTransport.Count > ulong.MaxValue - frames)
            return CommitError.Arithmetic;
        next = next with { AcceptedTransport = binding.Frames(next.AcceptedTransport.Count + frames) };
        if (content is { } advance)
        {
            if (AddContent(next.Content, advance.Amount, advance.Dsd, out ContentPosition position) is { } error)
                return error;
            next = next with { Content = position };
        }
        return null;
    }

    /// <summary>
    /// The history interval from the current snapshot to <paramref name="next"/>; null
    /// for zero frames
    /// </summary>
    public CommitError? PreviewInterval(PositionSnapshot next, ulong frames, ulong quantum, ulong valid, out Interval? interval)
    {
        interval = null;
        if (quantum != 0 && frames > ulong.MaxValue / quantum)
            return CommitError.Arithmetic;
        if (this.Snapshot.Binding is not { } binding)
            return CommitError.Binding;
        if (frames == 0)
            return null;
        interval = new Interval(
            this.Snapshot.AcceptedTransport.Count, next.AcceptedTransport.Count,
            new MappedPosition(
                this.Snapshot.Playback, this.Snapshot.Endpoint, this.Snapshot.Segment?.Id, binding,
                quantum == 0 ? PositionMode.Silence : PositionMode.Content, this.Snapshot.Content),
            next.Content, quantum, valid);
        return null;
    }

    /// <summary>
    /// Commits <paramref name="next"/> and appends <paramref name="interval"/>, if
    /// any
    /// </summary>
    public void Accept(PositionSnapshot next, Interval? interval)
    {
        if (interval is { } played)
            this._history.Append(played);
        this.Snapshot = next;
    }

    /// <summary>
    /// The snapshot after skipping <paramref name="frames"/> PCM frames of
    /// content
    /// </summary>
    public CommitError? PreviewSkip(PcmFrames frames, out PositionSnapshot next) =>
        this.PreviewSkipAudio(frames.Value, false, out next);

    /// <summary>
    /// The snapshot after skipping <paramref name="amount"/> units of content, DSD bits
    /// or PCM frames
    /// </summary>
    public CommitError? PreviewSkipAudio(ulong amount, bool dsd, out PositionSnapshot next)
    {
        next = this.Snapshot;
        if (AddContent(next.Content, amount, dsd, out ContentPosition position) is { } error)
            return error;
        next = next with { Content = position };
        return null;
    }

    /// <summary>
    /// Moves to playback epoch <paramref name="epoch"/>: the content, the boundary, the
    /// history and the clock reset
    /// </summary>
    public void InvalidatePlayback(PlaybackEpoch epoch)
    {
        this.Snapshot = this.Snapshot with { Playback = epoch, Segment = null, Content = ContentPosition.Unannounced, Boundary = null };
        this._history.Clear();
        this._clock = null;
        this._watermark = null;
    }

    /// <summary>
    /// Moves to endpoint epoch <paramref name="epoch"/>: the transport count restarts at
    /// zero in its unit, the binding drops, and the history and the clock reset
    /// </summary>
    public void InvalidateEndpoint(EndpointEpoch epoch)
    {
        OutputFrames transport = this.Snapshot.AcceptedTransport.Unit switch
        {
            OutputUnit.Pcm => OutputFrames.Pcm(new PcmFrames(0)),
            OutputUnit.Native => OutputFrames.Native(new NativeDsdFrames(0)),
            _ => OutputFrames.Dop(new CarrierFrames(0)),
        };
        this.Snapshot = this.Snapshot with { Endpoint = epoch, AcceptedTransport = transport, Binding = null };
        this._history.Clear();
        this._clock = null;
        this._lastPresented = null;
        this._watermark = null;
    }

    /// <summary>
    /// Accepts a clock observation for <paramref name="binding"/>, the bound output.
    /// Repeating the last observation is a no-op.
    /// </summary>
    public ClockObservationError? ObserveClock(OutputBinding? binding, ClockObservation input)
    {
        if (binding != input.Binding || input.Binding.Endpoint != this.Snapshot.Endpoint)
            return ClockObservationError.Binding;
        ulong? presented = null;
        if (input.Presentation.Kind != PresentationKind.Unavailable)
        {
            if (!input.Binding.Validate(input.Presentation.Frames))
                return ClockObservationError.Unit;
            presented = input.Presentation.Frames.Count;
        }
        if (this._lastInput is { } last)
        {
            if (input == last)
                return null;
            if (input.ObservedAt < last.ObservedAt)
                return ClockObservationError.BackwardsTime;
            if (input.ObservedAt == last.ObservedAt)
                return ClockObservationError.ConflictingObservation;
        }
        if (presented is { } point)
        {
            if (point > this.Snapshot.AcceptedTransport.Count)
                return ClockObservationError.BeyondAccepted;
            if (!input.Discontinuity && this._lastPresented is { } previous && point < previous)
                return ClockObservationError.BackwardsPresentation;
        }
        if (input.Discontinuity)
        {
            this._history.Clear();
            this._watermark = null;
            this._lastPresented = null;
        }
        if (presented is { } accepted)
        {
            this._lastPresented = accepted;
            this._watermark = accepted;
        }
        this._lastInput = input;
        this._clock = new ClockSnapshot(input, this.Snapshot);
        return null;
    }

    /// <summary>
    /// Drops the oldest interval
    /// </summary>
    public void RetireOne() => this._history.Pop();

    /// <summary>
    /// The committed position, the clock, the history coverage and the content position
    /// of the last presented frame
    /// </summary>
    public AudioPositionSnapshot View()
    {
        PositionLookup presented = PositionLookup.Unknown(PositionUnknown.ClockUnavailable);
        if (this._clock is { } snapshot && snapshot.Observation.Presentation.Kind != PresentationKind.Unavailable)
        {
            OutputBinding binding = snapshot.Observation.Binding;
            OutputFrames frames = snapshot.Observation.Presentation.Frames;
            presented = binding.Validate(frames) && this.Snapshot.Binding == binding
                ? this._history.Lookup(frames.Count)
                : PositionLookup.Unknown(PositionUnknown.EndpointEpoch);
        }
        return new AudioPositionSnapshot(this.Snapshot, this._clock, this._history.Coverage(), presented);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// <paramref name="content"/> advanced by <paramref name="amount"/> DSD bits when
    /// <paramref name="dsd"/>, PCM frames otherwise; fails when the unit differs or the sum
    /// overflows
    /// </summary>
    private static CommitError? AddContent(ContentPosition content, ulong amount, bool dsd, out ContentPosition next)
    {
        next = default;
        if (content.Count > ulong.MaxValue - amount)
            return CommitError.Arithmetic;
        ulong sum = content.Count + amount;
        if (content.Unit == ContentUnit.Pcm && !dsd)
        {
            next = ContentPosition.Pcm(new PcmFrames(sum));
            return null;
        }
        if (content.Unit == ContentUnit.Dsd && dsd)
        {
            next = ContentPosition.Dsd(new DsdBits(sum));
            return null;
        }
        return CommitError.Unit;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The committed position
    /// </summary>
    public PositionSnapshot Snapshot { get; private set; }

    /// <summary>
    /// True when the oldest interval ends before the last presented frame, so lookups of
    /// presented frames cannot reach it
    /// </summary>
    public bool RetireReady => this._history.Length != 0 && this._watermark is { } presented && this._history.Get(0).End < presented;

    #endregion
}
