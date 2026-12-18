// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Engine;

/// <summary>
/// Bounded, preallocated queue between one producer thread and one consumer thread,
/// lock-free. The producer pushes and reads <see cref="FreeSlots"/> and
/// <see cref="IsFull"/>; the consumer pops, peeks and reads <see cref="Count"/>. Positions run
/// over twice the capacity, so a full queue and an empty one differ without a spare
/// element.
/// </summary>
/// <typeparam name="T">Element type, moved by value</typeparam>
internal sealed class SpscQueue<T>
{
    #region Fields

    /// <summary>
    /// The elements, by index
    /// </summary>
    private readonly T[] _buffer;

    /// <summary>
    /// Position of the oldest element, written by the consumer
    /// </summary>
    private int _head;

    /// <summary>
    /// Position of the next element pushed, written by the producer
    /// </summary>
    private int _tail;

    #endregion

    #region Constructor

    /// <summary>
    /// Allocates a queue of <paramref name="capacity"/> elements; twice the capacity
    /// must fit in <see cref="int"/>, as the pool layout validation checks
    /// </summary>
    public SpscQueue(int capacity) => this._buffer = new T[capacity];

    #endregion

    #region Public methods

    /// <summary>
    /// Appends <paramref name="value"/>; false when the queue is full, and the value
    /// stays with the caller
    /// </summary>
    public bool TryPush(T value)
    {
        int position = this._tail;
        if (this.Distance(Volatile.Read(ref this._head), position) == this.Capacity)
            return false;
        this._buffer[this.Index(position)] = value;
        Volatile.Write(ref this._tail, this.Next(position));
        return true;
    }

    /// <summary>
    /// Removes the oldest element; false when the queue is empty
    /// </summary>
    public bool TryPop(out T value)
    {
        int position = this._head;
        if (position == Volatile.Read(ref this._tail))
        {
            value = default!;
            return false;
        }
        int index = this.Index(position);
        value = this._buffer[index];
        this._buffer[index] = default!;
        Volatile.Write(ref this._head, this.Next(position));
        return true;
    }

    /// <summary>
    /// Copies the oldest element without removing it; false when the queue is
    /// empty
    /// </summary>
    public bool TryPeek(out T value)
    {
        int position = this._head;
        if (position == Volatile.Read(ref this._tail))
        {
            value = default!;
            return false;
        }
        value = this._buffer[this.Index(position)];
        return true;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Elements from position <paramref name="from"/> to position <paramref name="to"/>
    /// </summary>
    private int Distance(int from, int to) => to >= from ? to - from : to + 2 * this.Capacity - from;

    /// <summary>
    /// Buffer index of <paramref name="position"/>
    /// </summary>
    private int Index(int position) => position < this.Capacity ? position : position - this.Capacity;

    /// <summary>
    /// The position after <paramref name="position"/>
    /// </summary>
    private int Next(int position) => position + 1 == 2 * this.Capacity ? 0 : position + 1;

    #endregion

    #region Properties

    /// <summary>
    /// Elements the queue holds when full
    /// </summary>
    private int Capacity => this._buffer.Length;

    /// <summary>
    /// Free elements, as the producer sees them
    /// </summary>
    public int FreeSlots => this.Capacity - this.Distance(Volatile.Read(ref this._head), this._tail);

    /// <summary>
    /// Queued elements, as the consumer sees them
    /// </summary>
    public int Count => this.Distance(this._head, Volatile.Read(ref this._tail));

    /// <summary>
    /// No element is free, as the producer sees it
    /// </summary>
    public bool IsFull => this.FreeSlots == 0;

    #endregion
}
