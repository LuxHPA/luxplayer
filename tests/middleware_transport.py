#!/usr/bin/env python3

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

"""Acceptance test of middleware mode over loopback, on the stdout output.

Run after publishing the player, with a Python that has the websockets package,
for example:

    python3 tests/middleware_transport.py publish/luxplayer

The script plays the server side of the Lux wire protocol against the player
process, on one WebSocket port with the control and audio paths: stale epochs, a slow consumer, a burst before Start, finite controls,
zero command IDs and durations, Stop and Flush with deferred controls, and DSD in
both bit orders.  It needs no audio device.
"""

from __future__ import annotations

import argparse
import json
import os
import queue
import re
import signal
import struct
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

from websockets.exceptions import ConnectionClosed
from websockets.sync.server import Server, ServerConnection, serve


MAGIC = b"LUXH"
HEADER = struct.Struct(">4sHI")
CONTROL = 1
AUDIO = 2
PROTOCOL_VERSION = 3
CONTROL_PATH = "/player/control"
AUDIO_PATH = "/player/audio"
UNITS = 1024
UNITY = 65_536
BLOCK_BYTES = UNITS * 8
MAX_CAPTURE_BYTES = 8 * 1024 * 1024
# The directory of the state directories of the players of the run
STATE_ROOT = ""
# PCM silence, and the DSD silence of the u8 container.
SILENCE = re.compile(rb"[\x00\x69]{16,}")
PCM = {
    "format": "pcm",
    "sample_type": "signed_integer",
    "valid_bits": 32,
    "slot_bits": 32,
    "endianness": "little",
    "sample_rate_hz": 48_000,
    "channels": 2,
}


class Lane:
    """The server side of one lane: a binary WebSocket read as one byte stream, where a
    message may hold several frames and a frame may span several messages."""

    def __init__(self, connection: ServerConnection) -> None:
        self.connection = connection
        self.path = connection.request.path if connection.request is not None else ""
        self.closed = threading.Event()
        self._buffer = bytearray()
        self._timeout: float | None = None

    def settimeout(self, timeout: float | None) -> None:
        self._timeout = timeout

    def recv(self, size: int) -> bytes:
        """Up to `size` bytes; empty once the player closed the lane. Raises TimeoutError
        after the timeout of the lane."""
        if not self._buffer and not self._receive(self._timeout):
            return b""
        chunk = bytes(self._buffer[:size])
        del self._buffer[:size]
        return chunk

    def readable(self, timeout: float) -> bool:
        """Whether bytes are there to read within `timeout` seconds."""
        if self._buffer:
            return True
        try:
            return self._receive(timeout)
        except TimeoutError:
            return False

    def sendall(self, data: bytes) -> None:
        self.connection.send(data)

    def close(self) -> None:
        self.connection.close()
        self.closed.set()

    def _receive(self, timeout: float | None) -> bool:
        """Appends the next message to the buffer; False once the player closed the lane."""
        try:
            message = self.connection.recv(timeout=timeout)
        except ConnectionClosed:
            return False
        assert isinstance(message, bytes), "text message on a lane"
        self._buffer.extend(message)
        return True


class Listener:
    """The HTTP port of the server: one WebSocket server whose upgrades the test takes as
    lanes, in the order the player opens them."""

    def __init__(self) -> None:
        self._lanes: queue.Queue[Lane] = queue.Queue()
        self._server: Server = serve(
            self._serve, "127.0.0.1", 0, compression=None, max_size=None, ping_interval=None
        )
        self._thread = threading.Thread(target=self._server.serve_forever, daemon=True)
        self._thread.start()
        self.port: int = self._server.socket.getsockname()[1]

    def accept(self, path: str) -> Lane:
        """The next lane, which must be the upgrade of `path`, within 10 s."""
        try:
            lane = self._lanes.get(timeout=10)
        except queue.Empty:
            raise AssertionError(f"the player did not open {path}") from None
        assert lane.path == path, (lane.path, path)
        return lane

    def close(self) -> None:
        while not self._lanes.empty():
            self._lanes.get().close()
        self._server.shutdown()
        self._thread.join(timeout=5)

    def _serve(self, connection: ServerConnection) -> None:
        """Hands the lane to the test and holds it open until the test closes it."""
        lane = Lane(connection)
        self._lanes.put(lane)
        lane.closed.wait()


def read_exact(sock: Lane, size: int) -> bytes:
    result = bytearray()
    while len(result) < size:
        chunk = sock.recv(size - len(result))
        if not chunk:
            raise AssertionError(f"EOF after {len(result)}/{size} bytes")
        result.extend(chunk)
    return bytes(result)


def read_frame(sock: Lane) -> tuple[int, bytes]:
    magic, kind, length = HEADER.unpack(read_exact(sock, HEADER.size))
    assert magic == MAGIC, magic
    return kind, read_exact(sock, length)


def control(message: dict[str, object]) -> bytes:
    body = json.dumps(message, separators=(",", ":")).encode()
    return HEADER.pack(MAGIC, CONTROL, len(body)) + body


def applied_gain(message: dict[str, object]) -> int:
    """The gain a volume_applied reports, checked to attenuate: the player maps the neutral volume onto its
    software scale, so the gain is not the one the server sent."""
    gain = message["left_gain_q16_16"]
    assert isinstance(gain, int) and 0 < gain < UNITY and message["right_gain_q16_16"] == gain, message
    return gain


def scaled_pair(left: int, right: int, gain: int) -> bytes:
    """A stereo sample as the player renders it at `gain`: the product shifted right by 16."""
    return struct.pack("<ii", (left * gain) >> 16, (right * gain) >> 16)


def read_control(sock: Lane, expected: str | None = None) -> dict[str, object]:
    while True:
        kind, body = read_frame(sock)
        assert kind == CONTROL, kind
        message = json.loads(body.decode())
        if message["type"] == "heartbeat":
            sock.sendall(control(message))
            continue
        if message["type"] == "log_lines":
            continue
        if expected is not None:
            assert message["type"] == expected, message
        return message


def read_control_no_echo(sock: Lane) -> dict[str, object]:
    kind, body = read_frame(sock)
    assert kind == CONTROL, kind
    return json.loads(body.decode())


def send_audio(
    sock: Lane,
    session: str,
    sequence: int,
    position: int,
    data: bytes,
    *,
    epoch: int = 1,
    units: int = UNITS,
) -> None:
    metadata = bytes.fromhex(session) + struct.pack(">QQQI", epoch, sequence, position, units)
    sock.sendall(HEADER.pack(MAGIC, AUDIO, len(metadata) + len(data)) + metadata + data)


class OutputCapture:
    """The stdout bytes without the long runs of silence, plus a count of all bytes.

    An open output writes silence for as long as it runs, as fast as it is read: past
    `maximum` bytes the runs go, in whole 8-byte steps, so that what is kept keeps the
    alignment of the stream. A payload whose first 8 bytes hold a byte that is not
    silence stays whole; past `maximum` of such bytes the oldest go.
    """

    def __init__(self, maximum: int = MAX_CAPTURE_BYTES) -> None:
        self.maximum = maximum
        self.data = bytearray()
        self.total = 0
        self.lock = threading.Lock()

    def append(self, chunk: bytes) -> None:
        with self.lock:
            self.total += len(chunk)
            self.data.extend(chunk)
            if len(self.data) > self.maximum:
                kept = bytearray()
                start = 0
                for run in SILENCE.finditer(self.data):
                    first = -(-run.start() // 8) * 8
                    end = run.end() // 8 * 8
                    if end > first:
                        kept += self.data[start:first]
                        start = end
                kept += self.data[start:]
                excess = len(kept) - self.maximum
                if excess > 0:
                    del kept[: -(-excess // 8) * 8]
                self.data = kept

    def snapshot(self) -> bytes:
        with self.lock:
            return bytes(self.data)

    def __len__(self) -> int:
        with self.lock:
            return self.total

    def __bytes__(self) -> bytes:
        return self.snapshot()

    def __contains__(self, value: object) -> bool:
        return value in self.snapshot()


def wait_output(output: OutputCapture, size: int) -> None:
    deadline = time.monotonic() + 10
    while len(output) < size and time.monotonic() < deadline:
        time.sleep(0.01)
    assert len(output) >= size, (len(output), size)


def wait_for_bytes(output: OutputCapture, expected: bytes) -> None:
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        if expected in output:
            return
        time.sleep(0.01)
    assert expected in output, (
        f"expected payload was not rendered: expected={expected[:64].hex()} "
        f"total_stdout={len(output)}"
    )


def wait_for_unique_payload(output: OutputCapture, expected: bytes, alignment: int) -> int:
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        raw = bytes(output)
        positions = []
        start = 0
        while True:
            offset = raw.find(expected, start)
            if offset < 0:
                break
            positions.append(offset)
            start = offset + 1
        if len(positions) == 1 and positions[0] % alignment == 0:
            return positions[0]
        time.sleep(0.01)
    raise AssertionError(
        f"payload not unique/aligned: expected={expected[:64].hex()} "
        f"count={bytes(output).count(expected)} bytes={len(output)} "
        f"window_tail={bytes(output)[-128:].hex()}"
    )


def wait_message(sock: Lane, expected: str) -> dict[str, object]:
    while True:
        message = read_control(sock)
        if message["type"] == expected:
            return message
        if message["type"] in ("playback_status", "credit", "clock_status"):
            continue
        if message["type"] == "error":
            raise AssertionError(f"player error before {expected}: {message!r}")
        raise AssertionError(f"unexpected player message before {expected}: {message!r}")


def wait_status(sock: Lane, expected_state: str) -> dict[str, object]:
    while True:
        message = read_control(sock)
        if message["type"] == "playback_status":
            if message["state"] == expected_state:
                return message
            continue
        if message["type"] == "error":
            raise AssertionError(f"player error before status {expected_state}: {message!r}")


def output_config(*, dsd: bool = False, output_buffer_kib: int | None = None) -> dict[str, object]:
    """The output configuration the server sends: stdout at 48 kHz, or with DSD64 in u8, which
    takes one byte per channel at 352.8 kHz."""
    return {
        "device": {"backend": "stdout"},
        # The player declares DSD only with a volume it does not apply itself
        "volume": "fixed" if dsd else "software",
        "dsd": "u8" if dsd else None,
        "access": "shared",
        "rates_hz": [48_000, 352_800] if dsd else [48_000],
        "output_buffer_kib": output_buffer_kib,
        "alsa_double_open": False,
        "alsa_pcm_bridge": False,
        "rate_change_delay_ms": 0,
        "dsd_switch_delay_ms": 0,
    }


def spawn_player(binary: Path, control_port: int) -> subprocess.Popen[bytes]:
    """Starts a player on stdout, with a state directory of its own under the one of the run:
    its id lives under XDG_STATE_HOME on Linux and FreeBSD, and under HOME on macOS."""
    state = tempfile.mkdtemp(dir=STATE_ROOT)
    environment = dict(os.environ, HOME=state, XDG_STATE_HOME=state)
    argv = [str(binary), "--middleware", f"127.0.0.1:{control_port}", "--stdout"]
    return subprocess.Popen(argv, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=environment)


def drain_process_stdout(player: subprocess.Popen[bytes], output: OutputCapture) -> threading.Thread:
    def drain() -> None:
        assert player.stdout is not None
        # BufferedReader.read(n) may wait for n bytes, while the player writes a pool
        # block in smaller chunks: read the descriptor directly to see each one.
        while chunk := os.read(player.stdout.fileno(), 8192):
            output.append(chunk)

    thread = threading.Thread(target=drain, daemon=True)
    thread.start()
    return thread


def handshake(
    listener: Listener,
    *,
    session: str,
    token: str,
    output: dict[str, object] | None = None,
    expected_format: dict[str, object] | None = None,
) -> tuple[Lane, Lane, dict[str, object]]:
    """Opens the session and configures the player, which answers the configuration before it
    declares its formats and its information."""
    control_socket = listener.accept(CONTROL_PATH)
    control_socket.settimeout(5)
    hello = read_control(control_socket, "hello")
    assert hello["config_source"] == "server" and hello.get("capabilities") is None, hello
    control_socket.sendall(
        control(
            {
                "type": "welcome",
                "session": session,
                "audio_token": token,
                "heartbeat_interval_ms": 2_000,
                "timeout_ms": 30_000,
                "protocol_version": PROTOCOL_VERSION,
                "resume_token": "AAAAAAAAAAAAAAAAAAAAAA",
                "grace_ms": 60_000,
                "resumed": False,
            }
        )
    )
    audio_socket = listener.accept(AUDIO_PATH)
    audio_socket.settimeout(5)
    attach = read_control(audio_socket, "attach_audio")
    assert attach["session"] == session and attach["audio_token"] == token
    audio_socket.sendall(control({"type": "audio_attached", "session": session}))
    control_socket.sendall(control({"type": "session_ready", "session": session}))
    control_socket.sendall(
        control(
            {
                "type": "set_output_config",
                "session": session,
                "request_id": "1",
                "config": {key: value for key, value in (output or output_config()).items() if value is not None},
            }
        )
    )
    applied = wait_message(control_socket, "output_config_applied")
    assert applied["request_id"] == "1" and applied["result"] == "applied", applied
    capabilities = wait_message(control_socket, "capabilities_changed")["capabilities"]
    assert isinstance(capabilities, dict)
    assert (expected_format or PCM) in capabilities["formats"], capabilities
    wait_message(control_socket, "player_info_changed")
    return control_socket, audio_socket, hello


def prepare_start(
    control_socket: Lane,
    session: str,
    epoch: int,
    format_description: dict[str, object],
    *,
    start: bool = True,
    gain_q16_16: int | None = None,
    neutral_volume: int = 100,
) -> int:
    """Prepares `epoch` and starts it. A gain is applied first: the player starts from
    volume 0, as R2 does until the first audg."""
    control_socket.sendall(
        control(
            {
                "type": "prepare",
                "session": session,
                "epoch": str(epoch),
                "format": format_description,
                "start_position": "0",
                "latency_units": "0",
                "processing": "0",
            }
        )
    )
    prepared = wait_message(control_socket, "prepared")
    assert prepared["epoch"] == str(epoch) and prepared["format"] == format_description, prepared
    assert_stdout_output(prepared, format_description)
    credit = wait_message(control_socket, "credit")
    granted = int(credit["total_granted_bytes"])
    assert granted >= BLOCK_BYTES, credit
    if gain_q16_16 is not None:
        control_socket.sendall(
            control(
                {
                    "type": "volume",
                    "session": session,
                    "epoch": str(epoch),
                    "left_gain_q16_16": gain_q16_16,
                    "right_gain_q16_16": gain_q16_16,
                    "fixed": False,
                    "neutral_volume": neutral_volume,
                    "reported": False,
                }
            )
        )
        wait_volume_applied(control_socket)
    if start:
        control_socket.sendall(control({"type": "start", "session": session, "epoch": str(epoch)}))
    return granted


def assert_stdout_output(prepared: dict[str, object], format_description: dict[str, object]) -> None:
    """Prepared repeats the DSP latency and declares what stdout actually opened."""
    assert prepared["latency_units"] == "0", prepared
    output = prepared["output"]
    assert output["access"] is None and output["delay_us"] is None, output
    assert output["volume"] in ("software", "hardware", "fixed"), output
    device = output["format"]
    if format_description["format"] == "pcm":
        assert device["format"] == "pcm", output
        assert device["sample_rate_hz"] == format_description["sample_rate_hz"], output
        assert device["device_rate_hz"] is None, output
    else:
        assert device["format"] == "dsd", output
        assert device["bit_rate_hz"] == format_description["bit_rate_hz"], output


def stop_epoch(control_socket: Lane, session: str, epoch: int) -> dict[str, object]:
    control_socket.sendall(control({"type": "stop", "session": session, "epoch": str(epoch)}))
    stopped = wait_message(control_socket, "stopped")
    assert stopped["epoch"] == str(epoch), stopped
    return stopped


def wait_control_result(
    control_socket: Lane,
    command_id: int,
    phase: str | None = None,
    timeout: float = 5,
) -> dict[str, object]:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = read_control(control_socket)
        if message["type"] == "control_result" and int(message["command_id"]) == command_id:
            if phase is None or message["phase"] == phase:
                return message
            continue
        if message["type"] in ("playback_status", "credit", "clock_status"):
            continue
        if message["type"] == "error":
            raise AssertionError(f"control {command_id} failed: {message!r}")
    raise AssertionError(f"control result timeout id={command_id} phase={phase}")


def wait_clock_jiffies(control_socket: Lane, timeout: float = 5) -> int:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = read_control(control_socket)
        if message["type"] in ("clock_status", "playback_status"):
            player_jiffies = message.get("player_jiffies")
            if player_jiffies is not None:
                return int(player_jiffies)
        if message["type"] == "error":
            raise AssertionError(message)
    raise AssertionError("clock status timeout")


def wait_volume_applied(
    control_socket: Lane, timeout: float = 5
) -> tuple[dict[str, object], list[dict[str, object]]]:
    deadline = time.monotonic() + timeout
    results: list[dict[str, object]] = []
    while time.monotonic() < deadline:
        message = read_control(control_socket)
        if message["type"] == "volume_applied":
            return message, results
        if message["type"] == "control_result":
            results.append(message)
            continue
        if message["type"] in ("playback_status", "credit", "clock_status"):
            continue
        if message["type"] == "error":
            raise AssertionError(message)
        raise AssertionError(f"unexpected message before volume_applied: {message!r}")
    raise AssertionError("volume_applied timeout")


def close_process_case(
    player: subprocess.Popen[bytes],
    stdout_thread: threading.Thread | None,
    sockets: tuple[Lane | Listener | None, ...],
) -> None:
    for sock in sockets:
        if sock is not None:
            try:
                sock.close()
            except OSError:
                pass
    if player.poll() is None:
        player.send_signal(signal.SIGTERM)
        try:
            player.wait(timeout=5)
        except subprocess.TimeoutExpired:
            player.kill()
            player.wait(timeout=5)
    if stdout_thread is not None:
        stdout_thread.join(timeout=2)


def run_stale_epoch_case(binary: Path) -> None:
    listener = Listener()
    session = "0123456789abcdef0123456789abcdef"
    token = "abcdefabcdefabcdefabcdefabcdefab"
    player = spawn_player(binary, listener.port)
    output = OutputCapture()
    stdout_thread = drain_process_stdout(player, output)
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    try:
        control_socket, audio_socket, _ = handshake(
            listener, session=session, token=token
        )
        prepare_start(control_socket, session, 1, PCM, gain_q16_16=UNITY)
        first = bytes(2 * BLOCK_BYTES)
        send_audio(audio_socket, session, 0, 0, first, epoch=1, units=2 * UNITS)
        wait_output(output, len(first))
        control_socket.sendall(
            control(
                {
                    "type": "end_of_stream",
                    "session": session,
                    "epoch": "1",
                    "next_sequence": "1",
                    "end_position": str(2 * UNITS),
                }
            )
        )
        wait_status(control_socket, "ended")
        stop_epoch(control_socket, session, 1)
        time.sleep(0.25)
        prepare_start(control_socket, session, 2, PCM)
        control_socket.sendall(control({"type": "pause", "session": session, "epoch": "2"}))
        paused_before = wait_status(control_socket, "paused")
        time.sleep(0.25)
        stale = struct.pack("<ii", 0x3F000000, -0x3F000000) * (2 * UNITS)
        send_audio(audio_socket, session, 0, 0, stale, epoch=1, units=2 * UNITS)
        time.sleep(0.4)
        paused_after = wait_status(control_socket, "paused")
        assert paused_after["position"] == paused_before["position"]
        assert paused_after["total_consumed_bytes"] == paused_before["total_consumed_bytes"]
        assert stale not in output, "stale epoch payload reached stdout"
        current = struct.pack("<ii", 0x12000000, -0x12000000) * (2 * UNITS)
        control_socket.sendall(control({"type": "resume", "session": session, "epoch": "2"}))
        wait_status(control_socket, "playing")
        send_audio(audio_socket, session, 0, 0, current, epoch=2, units=2 * UNITS)
        wait_for_unique_payload(output, current, 8)
        stop_epoch(control_socket, session, 2)
        print("PASS middleware stale epoch discard and replacement")
    finally:
        close_process_case(
            player,
            stdout_thread,
            (control_socket, audio_socket, listener),
        )


def run_slow_consumer_case(binary: Path) -> None:
    listener = Listener()
    session = "0123456789abcdef0123456789abcdef"
    token = "abcdefabcdefabcdefabcdefabcdefab"
    player = spawn_player(binary, listener.port)
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    try:
        control_socket, audio_socket, _ = handshake(
            listener, session=session, token=token, output=output_config(output_buffer_kib=128)
        )

        granted = prepare_start(control_socket, session, 1, PCM)
        initial_credit = granted
        sent = 0
        block = bytes(BLOCK_BYTES)
        while sent + BLOCK_BYTES <= initial_credit:
            send_audio(audio_socket, session, sent // BLOCK_BYTES, sent // 8, block, epoch=1)
            sent += BLOCK_BYTES
        assert sent >= BLOCK_BYTES, "slow-consumer fixture could not submit one granted block"
        observed_credit = initial_credit
        deadline = time.monotonic() + 0.75
        control_socket.settimeout(5)
        while time.monotonic() < deadline:
            if not control_socket.readable(0.05):
                continue
            message = read_control_no_echo(control_socket)
            if message["type"] == "credit":
                observed_credit = max(observed_credit, int(message["total_granted_bytes"]))
            elif message["type"] == "error":
                raise AssertionError(f"player error under slow consumer: {message!r}")
        assert observed_credit <= initial_credit + sent, (initial_credit, observed_credit, sent)
        stop_epoch(control_socket, session, 1)
        print("PASS middleware slow-consumer bounded credit/reclaim/stop")
    except Exception as error:
        if player.poll() is None:
            player.send_signal(signal.SIGTERM)
            try:
                player.wait(timeout=2)
            except subprocess.TimeoutExpired:
                player.kill()
                player.wait(timeout=5)
        stderr = player.stderr.read().decode(errors="replace") if player.stderr else ""
        raise AssertionError(
            f"slow-consumer case failed: {error}; player_exit={player.returncode}; stderr={stderr!r}"
        ) from error
    finally:
        close_process_case(
            player,
            None,
            (control_socket, audio_socket, listener),
        )


def run_prestart_burst_case(binary: Path) -> None:
    listener = Listener()
    session = "0123456789abcdef0123456789abcdef"
    token = "abcdefabcdefabcdefabcdefabcdefab"
    player = spawn_player(binary, listener.port)
    output = OutputCapture()
    stdout_thread = drain_process_stdout(player, output)
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    try:
        control_socket, audio_socket, _ = handshake(
            listener, session=session, token=token
        )
        control_socket.settimeout(1)
        prepare_start(control_socket, session, 1, PCM, start=False)
        control_socket.sendall(
            control(
                {
                    "type": "volume",
                    "session": session,
                    "epoch": "1",
                    "left_gain_q16_16": 32_768,
                    "right_gain_q16_16": 32_768,
                    "fixed": False,
                    "neutral_volume": 90,
                    "reported": False,
                }
            )
        )
        saw_prestart_volume = False
        deadline = time.monotonic() + 0.5
        while time.monotonic() < deadline:
            if not control_socket.readable(0.05):
                continue
            message = read_control_no_echo(control_socket)
            if message["type"] == "volume_applied":
                saw_prestart_volume = True
            if message["type"] == "error":
                raise AssertionError(f"pre-Start volume error: {message!r}")
        assert saw_prestart_volume, "held volume was not applied before Start"
        control_socket.sendall(control({"type": "start", "session": session, "epoch": "1"}))
        control_socket.sendall(
            control(
                {
                    "type": "volume",
                    "session": session,
                    "epoch": "1",
                    "left_gain_q16_16": 32_768,
                    "right_gain_q16_16": 32_768,
                    "fixed": False,
                    "neutral_volume": 90,
                    "reported": False,
                }
            )
        )
        control_socket.sendall(control({"type": "pause", "session": session, "epoch": "1"}))
        gain: int | None = None
        saw_paused = False
        deadline = time.monotonic() + 5
        while time.monotonic() < deadline and not (gain is not None and saw_paused):
            message = read_control_no_echo(control_socket)
            if message["type"] == "volume_applied":
                gain = applied_gain(message)
            elif message["type"] == "playback_status" and message.get("state") == "paused":
                saw_paused = True
            elif message["type"] == "error":
                raise AssertionError(f"burst control error: {message!r}")
        assert gain is not None and saw_paused, (gain, saw_paused)
        control_socket.sendall(control({"type": "resume", "session": session, "epoch": "1"}))
        wait_status(control_socket, "playing")
        source = struct.pack("<ii", 0x20000000, -0x20000000) * (2 * UNITS)
        send_audio(audio_socket, session, 0, 0, source, epoch=1, units=2 * UNITS)
        expected = scaled_pair(0x20000000, -0x20000000, gain) * (2 * UNITS)
        wait_for_unique_payload(output, expected, 8)
        stop_epoch(control_socket, session, 1)
        print("PASS middleware pre-Start volume fence and FIFO Start/Volume/Pause burst")
    finally:
        close_process_case(
            player,
            stdout_thread,
            (control_socket, audio_socket, listener),
        )


def reverse_bits8(value: int) -> int:
    return int(f"{value:08b}"[::-1], 2)


def run_dsd_case(binary: Path, *, bit_order: str = "msb_first") -> None:
    listener = Listener()
    session = "0123456789abcdef0123456789abcdef"
    token = "abcdefabcdefabcdefabcdefabcdefab"
    player = spawn_player(binary, listener.port)
    output = OutputCapture()
    stdout_thread = drain_process_stdout(player, output)
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    dsd = {
        "format": "dsd",
        "packing": "raw",
        "layout": "interleaved",
        "bit_rate_hz": 2_822_400,
        "channels": 2,
        "bit_order": bit_order,
    }
    try:
        control_socket, audio_socket, _ = handshake(
            listener,
            session=session,
            token=token,
            output=output_config(dsd=True),
            expected_format=dsd,
        )
        prepare_start(control_socket, session, 1, dsd, gain_q16_16=UNITY)
        source = bytes.fromhex("963d1e72a4c83f51")
        # LSB-first input is sent bit-reversed; stdout carries MSB-first bytes, so the
        # expected output is the same for both orders. Non-palindromic bytes catch a
        # missing or doubled reversal.
        if bit_order == "lsb_first":
            source = bytes(reverse_bits8(byte) for byte in source)
        payload = source * 2
        send_audio(audio_socket, session, 0, 0, payload, epoch=1, units=64)
        control_socket.sendall(
            control(
                {
                    "type": "end_of_stream",
                    "session": session,
                    "epoch": "1",
                    "next_sequence": "1",
                    "end_position": "64",
                }
            )
        )
        wait_status(control_socket, "ended")
        expected_payload = payload if bit_order == "msb_first" else bytes.fromhex(
            "963d1e72a4c83f51"
        ) * 2
        expected = b"".join(b"\x00\x00\x00" + bytes((byte,)) for byte in expected_payload)
        wait_for_unique_payload(output, expected, 4)
        stop_epoch(control_socket, session, 1)
        print(f"PASS middleware advertised DSD raw-u8 {bit_order} bit order")
    finally:
        close_process_case(
            player,
            stdout_thread,
            (control_socket, audio_socket, listener),
        )


def run_finite_controls_case(binary: Path) -> None:
    listener = Listener()
    session = "0123456789abcdef0123456789abcdef"
    token = "abcdefabcdefabcdefabcdefabcdefab"
    player = spawn_player(binary, listener.port)
    output = OutputCapture()
    stdout_thread = drain_process_stdout(player, output)
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    try:
        control_socket, audio_socket, _ = handshake(
            listener, session=session, token=token
        )
        prepare_start(control_socket, session, 1, PCM)
        payload = struct.pack("<ii", 0x10000000, -0x10000000) * UNITS
        send_audio(audio_socket, session, 0, 0, payload, epoch=1, units=UNITS)
        # The checks below follow the control phases on the wire; stdout timing is
        # not measured.
        wait_output(output, BLOCK_BYTES)

        # A pause with a positive duration reports Applied, then Completed.
        control_socket.sendall(
            control(
                {
                    "type": "pause_for",
                    "session": session,
                    "epoch": "1",
                    "command_id": "1",
                    "duration_ms": 20,
                }
            )
        )
        applied = wait_control_result(control_socket, 1, "applied")
        assert applied["error"] is None and applied["position_quality"] == "estimated", applied
        control_socket.sendall(
            control(
                {
                    "type": "volume",
                    "session": session,
                    "epoch": "1",
                    "left_gain_q16_16": 32768,
                    "right_gain_q16_16": 32768,
                    "fixed": False,
                    "neutral_volume": 90,
                    "reported": False,
                }
            )
        )
        volume_while_paused, paused_results = wait_volume_applied(control_socket)
        assert volume_while_paused["epoch"] == "1", volume_while_paused
        completed = next((result for result in paused_results if result["command_id"] == "1" and result["phase"] == "completed"), None)
        if completed is None:
            completed = wait_control_result(control_socket, 1, "completed")
        assert completed["error"] is None, completed

        # A repeated command ID is rejected as stale and not executed again.
        for command_id in (1,):
            control_socket.sendall(
                control(
                    {
                        "type": "pause_for",
                        "session": session,
                        "epoch": "1",
                        "command_id": str(command_id),
                        "duration_ms": 20,
                    }
                )
            )
            rejected = wait_control_result(control_socket, command_id, "rejected")
            assert rejected["error"] == "stale_command", rejected

        control_socket.sendall(
            control(
                {
                    "type": "skip",
                    "session": session,
                    "epoch": "1",
                    "command_id": "2",
                    "duration_ms": 20,
                }
            )
        )
        skip_applied = wait_control_result(control_socket, 2, "applied")
        assert skip_applied["error"] is None, skip_applied
        skip_completed = wait_control_result(control_socket, 2, "completed")
        assert int(skip_completed["advanced_units"]) >= 0, skip_completed

        now_jiffies = wait_clock_jiffies(control_socket)
        control_socket.sendall(
            control(
                {
                    "type": "resume_at",
                    "session": session,
                    "epoch": "1",
                    "command_id": "3",
                    "deadline_jiffies": (now_jiffies + 100) & 0xFFFFFFFF,
                }
            )
        )
        scheduled = wait_control_result(control_socket, 3, "applied")
        assert scheduled["error"] is None, scheduled
        control_socket.sendall(
            control(
                {
                    "type": "volume",
                    "session": session,
                    "epoch": "1",
                    "left_gain_q16_16": 49152,
                    "right_gain_q16_16": 49152,
                    "fixed": False,
                    "neutral_volume": 96,
                    "reported": False,
                }
            )
        )
        volume_while_scheduled, scheduled_results = wait_volume_applied(control_socket)
        assert volume_while_scheduled["epoch"] == "1", volume_while_scheduled
        resumed = next((result for result in scheduled_results if result["command_id"] == "3" and result["phase"] == "completed"), None)
        if resumed is None:
            resumed = wait_control_result(control_socket, 3, "completed", timeout=5)
        assert resumed["error"] is None, resumed

        # A finite command still running when Stop arrives is superseded; stdout writes as
        # fast as it is read, so the pause may have completed first. Its result comes
        # before Stopped either way.
        control_socket.sendall(
            control(
                {
                    "type": "pause_for",
                    "session": session,
                    "epoch": "1",
                    "command_id": "4",
                    "duration_ms": 2000,
                }
            )
        )
        wait_control_result(control_socket, 4, "applied")
        control_socket.sendall(control({"type": "stop", "session": session, "epoch": "1"}))
        ended = wait_control_result(control_socket, 4)
        assert ended["phase"] in ("completed", "superseded") and ended["error"] is None, ended
        stopped = wait_message(control_socket, "stopped")
        assert stopped["epoch"] == "1", stopped
        print("PASS middleware finite PauseFor/Skip phases, stale IDs, and Stop")
    finally:
        close_process_case(
            player,
            stdout_thread,
            (control_socket, audio_socket, listener),
        )


def run_zero_command_case(binary: Path) -> None:
    """A command_id of zero is rejected as a protocol violation."""
    listener = Listener()
    session = "fedcba9876543210fedcba9876543210"
    token = "1234567890abcdef1234567890abcdef"
    player = spawn_player(binary, listener.port)
    stdout_thread = drain_process_stdout(player, OutputCapture())
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    try:
        control_socket, audio_socket, _ = handshake(
            listener, session=session, token=token
        )
        control_socket.sendall(
            control(
                {
                    "type": "pause_for",
                    "session": session,
                    "epoch": "1",
                    "command_id": "0",
                    "duration_ms": 1,
                }
            )
        )
        deadline = time.monotonic() + 5
        while time.monotonic() < deadline:
            try:
                message = read_control(control_socket)
            except AssertionError as error:
                assert "EOF" in str(error), error
                break
            if message["type"] == "clock_status":
                continue
            if message["type"] == "error":
                assert message["code"] == "protocol_violation", message
                break
            raise AssertionError(f"zero command_id was not rejected: {message!r}")
        else:
            raise AssertionError("zero command_id rejection timed out")
        print("PASS middleware zero command_id protocol rejection")
    finally:
        close_process_case(
            player,
            stdout_thread,
            (control_socket, audio_socket, listener),
        )


def run_zero_duration_case(binary: Path) -> None:
    listener = Listener()
    session = "00112233445566778899aabbccddeeff"
    token = "ffeeddccbbaa99887766554433221100"
    player = spawn_player(binary, listener.port)
    stdout_thread = drain_process_stdout(player, OutputCapture())
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    try:
        control_socket, audio_socket, _ = handshake(
            listener, session=session, token=token
        )
        prepare_start(control_socket, session, 1, PCM)
        control_socket.sendall(
            control(
                {
                    "type": "pause_for",
                    "session": session,
                    "epoch": "1",
                    "command_id": "1",
                    "duration_ms": 0,
                }
            )
        )
        applied = wait_control_result(control_socket, 1, "applied")
        completed = wait_control_result(control_socket, 1, "completed")
        assert applied["error"] is None and completed["error"] is None, (applied, completed)
        stopped = stop_epoch(control_socket, session, 1)
        assert stopped["epoch"] == "1", stopped
        print("PASS middleware zero-duration finite control is a no-op with Applied/Completed")
    finally:
        close_process_case(
            player,
            stdout_thread,
            (control_socket, audio_socket, listener),
        )


def run_deferred_terminal_case(binary: Path, terminal: str) -> None:
    listener = Listener()
    session = "abcdef0123456789abcdef0123456789"
    token = "fedcba9876543210fedcba9876543210"
    player = spawn_player(binary, listener.port)
    stdout_thread = drain_process_stdout(player, OutputCapture())
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    try:
        control_socket, audio_socket, _ = handshake(
            listener, session=session, token=token
        )
        prepare_start(control_socket, session, 1, PCM)
        send_audio(audio_socket, session, 0, 0, bytes(BLOCK_BYTES), epoch=1, units=UNITS)
        control_socket.sendall(
            control(
                {
                    "type": "pause_for",
                    "session": session,
                    "epoch": "1",
                    "command_id": "10",
                    "duration_ms": 2000,
                }
            )
        )
        wait_control_result(control_socket, 10, "applied")
        queued = b"".join(
            [
                control(
                    {
                        "type": "volume",
                        "session": session,
                        "epoch": "1",
                        "left_gain_q16_16": 32768,
                        "right_gain_q16_16": 32768,
                        "fixed": False,
                        "neutral_volume": 90,
                        "reported": False,
                    }
                ),
                control(
                    {
                        "type": "pause_for",
                        "session": session,
                        "epoch": "1",
                        "command_id": "11",
                        "duration_ms": 1000,
                    }
                ),
                control(
                    {
                        "type": "skip",
                        "session": session,
                        "epoch": "1",
                        "command_id": "12",
                        "duration_ms": 1000,
                    }
                ),
                control({"type": terminal, "session": session, "epoch": "1"}),
            ]
        )
        control_socket.sendall(queued)
        terminal_type = "stopped" if terminal == "stop" else "flushed"
        receipts: dict[int, list[str]] = {10: [], 11: [], 12: []}
        terminal_seen = False
        deadline = time.monotonic() + 5
        while time.monotonic() < deadline and not terminal_seen:
            message = read_control(control_socket)
            if message["type"] == "control_result" and int(message["command_id"]) in receipts:
                receipts[int(message["command_id"])].append(str(message["phase"]))
            elif message["type"] == terminal_type:
                terminal_seen = True
            elif message["type"] in ("playback_status", "credit", "clock_status", "volume_applied"):
                continue
            elif message["type"] == "error":
                raise AssertionError(message)
        assert terminal_seen, f"{terminal} terminal receipt missing: {receipts!r}"
        # Stdout writes as fast as it is read, so a pause or skip may end before the
        # terminal arrives: each command ends once, completed or superseded, and one the
        # player took from the queue first reports applied.
        assert receipts[10] in (["completed"], ["superseded"]), receipts
        assert all(
            phases in (["superseded"], ["applied", "completed"], ["applied", "superseded"])
            for phases in (receipts[11], receipts[12])
        ), receipts
        print(f"PASS middleware finite deferred receipts exactly once before {terminal_type}")
    finally:
        close_process_case(
            player,
            stdout_thread,
            (control_socket, audio_socket, listener),
        )


def run_sigterm_case(binary: Path) -> None:
    """SIGTERM stops a connected player in order: it exits with 0."""
    listener = Listener()
    session = "0123456789abcdef0123456789abcdef"
    token = "abcdef0123456789abcdef0123456789"
    player = spawn_player(binary, listener.port)
    stdout_thread = drain_process_stdout(player, OutputCapture())
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    try:
        control_socket, audio_socket, _ = handshake(
            listener, session=session, token=token
        )
        # The player waits between epochs, on its lanes, when the signal arrives
        wait_clock_jiffies(control_socket)
        time.sleep(2)
        player.send_signal(signal.SIGTERM)
        player.wait(timeout=5)
        stderr = player.stderr.read().decode(errors="replace") if player.stderr else ""
        assert player.returncode == 0, f"player exit {player.returncode}: {stderr}"
        print("PASS middleware SIGTERM orderly stop")
    finally:
        close_process_case(
            player,
            stdout_thread,
            (control_socket, audio_socket, listener),
        )


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("binary", type=Path)
    parser.add_argument(
        "--case",
        choices=("full", "stale", "slow", "prestart", "finite", "zero-command", "zero-duration", "deferred-stop", "deferred-flush", "dsd", "dsd-lsb", "sigterm"),
        default="full",
    )
    args = parser.parse_args()
    global STATE_ROOT
    # The state directories of the players, removed with the run
    with tempfile.TemporaryDirectory(prefix="luxplayer-e2e-") as STATE_ROOT:
        run_case(args)


def run_case(args: argparse.Namespace) -> None:
    if args.case == "stale":
        run_stale_epoch_case(args.binary)
        return
    if args.case == "slow":
        run_slow_consumer_case(args.binary)
        return
    if args.case == "prestart":
        run_prestart_burst_case(args.binary)
        return
    if args.case == "finite":
        run_finite_controls_case(args.binary)
        return
    if args.case == "zero-command":
        run_zero_command_case(args.binary)
        return
    if args.case == "sigterm":
        run_sigterm_case(args.binary)
        return
    if args.case == "zero-duration":
        run_zero_duration_case(args.binary)
        return
    if args.case == "deferred-stop":
        run_deferred_terminal_case(args.binary, "stop")
        return
    if args.case == "deferred-flush":
        run_deferred_terminal_case(args.binary, "flush")
        return
    if args.case == "dsd":
        run_dsd_case(args.binary)
        return
    if args.case == "dsd-lsb":
        run_dsd_case(args.binary, bit_order="lsb_first")
        return
    listener = Listener()
    session = "0123456789abcdef0123456789abcdef"
    token = "abcdefabcdefabcdefabcdefabcdefab"
    player = spawn_player(args.binary, listener.port)
    output = OutputCapture()

    stdout_thread = drain_process_stdout(player, output)
    control_socket: Lane | None = None
    audio_socket: Lane | None = None
    try:
        control_socket, audio_socket, _ = handshake(
            listener, session=session, token=token, expected_format=PCM
        )
        control_socket.sendall(
            control(
                {
                    "type": "prepare",
                    "session": session,
                    "epoch": "1",
                    "format": PCM,
                    "start_position": "0",
                    "latency_units": "0",
                    "processing": "0",
                }
            )
        )
        prepared = wait_message(control_socket, "prepared")
        assert prepared["epoch"] == "1" and prepared["format"] == PCM
        assert_stdout_output(prepared, PCM)
        credit = wait_message(control_socket, "credit")
        assert int(credit["total_granted_bytes"]) >= 2 * BLOCK_BYTES
        control_socket.sendall(control({"type": "start", "session": session, "epoch": "1"}))

        silence = bytes(BLOCK_BYTES)
        send_audio(audio_socket, session, 0, 0, silence)
        wait_output(output, BLOCK_BYTES)
        control_socket.sendall(
            control(
                {
                    "type": "pause",
                    "session": session,
                    "epoch": "1",
                }
            )
        )
        wait_status(control_socket, "paused")
        control_socket.sendall(control({"type": "resume", "session": session, "epoch": "1"}))
        wait_status(control_socket, "playing")
        control_socket.sendall(
            control(
                {
                    "type": "volume",
                    "session": session,
                    "epoch": "1",
                    "left_gain_q16_16": 32_768,
                    "right_gain_q16_16": 32_768,
                    "fixed": False,
                    "neutral_volume": 90,
                    "reported": False,
                }
            )
        )
        gain = applied_gain(wait_message(control_socket, "volume_applied"))

        sample = struct.pack("<ii", 0x20000000, -0x20000000)
        second = sample * UNITS
        control_socket.sendall(
            control(
                {
                    "type": "end_of_stream",
                    "session": session,
                    "epoch": "1",
                    "next_sequence": "2",
                    "end_position": str(2 * UNITS),
                }
            )
        )
        time.sleep(0.05)
        send_audio(audio_socket, session, 1, UNITS, second)
        expected = scaled_pair(0x20000000, -0x20000000, gain) * UNITS
        wait_for_unique_payload(output, expected, 8)
        wait_status(control_socket, "ended")
        control_socket.sendall(control({"type": "stop", "session": session, "epoch": "1"}))
        stopped = wait_message(control_socket, "stopped")
        assert stopped["position"] == str(2 * UNITS), stopped
        print("PASS middleware stdout PCM32/pause-resume/volume/EOS/stop")
    finally:
        for sock in (control_socket, audio_socket, listener):
            if sock is not None:
                try:
                    sock.close()
                except OSError:
                    pass
        if player.poll() is None:
            player.send_signal(signal.SIGTERM)
            try:
                player.wait(timeout=5)
            except subprocess.TimeoutExpired:
                player.kill()
                player.wait(timeout=5)
        stdout_thread.join(timeout=2)
        if player.returncode not in (0, -signal.SIGTERM):
            stderr = player.stderr.read().decode(errors="replace") if player.stderr else ""
            print(f"player exit {player.returncode}: {stderr}", file=sys.stderr)


if __name__ == "__main__":
    main()
