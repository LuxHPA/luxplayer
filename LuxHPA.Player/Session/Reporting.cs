// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Session;

/// <summary>
/// Output position captured by the output adapter in a single executor turn. Sequence and times share one
/// origin for the adapter's whole life.
/// </summary>
/// <param name="Sequence">Order of the capture; it never decreases, and a repeated value repeats the
/// capture</param>
/// <param name="CapturedAt">When the adapter took the capture</param>
/// <param name="Context">The control context the output ran on; a capture from an older one is ignored</param>
/// <param name="Position">The committed position and, when available, the clock observation behind it</param>
internal readonly record struct PositionCapture(
    ObservationSeq Sequence, MonotonicTime CapturedAt, ControlContext Context, AudioPositionSnapshot Position);
