"""Process wrapper for the headless Terraria protocol body (C# / .NET 9).

The body speaks Terraria's multiplayer protocol (``Terraria329`` on 1.4.6.2),
emits a ``STATE: {...}`` JSON line every two seconds and accepts human-style
commands on stdin (``<bot name> <command>``).  This module turns that into a
small, thread-safe Python API.  It never touches game memory or save files.
"""

from __future__ import annotations

import copy
import json
import os
import shutil
import subprocess
import threading
import time
from collections import deque
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Optional


class BodyError(RuntimeError):
    """The protocol body could not start, stopped, or rejected an operation."""


def repo_root() -> Path:
    """Best-effort repository root when running from a source checkout."""
    return Path(__file__).resolve().parents[2]


def default_body_dll() -> Path:
    env = os.environ.get("TERRA_BODY_DLL")
    if env:
        return Path(env)
    return repo_root() / "body" / "bin" / "Release" / "net9.0" / "terraria-bot.dll"


def default_dotnet() -> str:
    return os.environ.get("TERRA_DOTNET") or shutil.which("dotnet") or "dotnet"


@dataclass
class BodyConfig:
    host: str = "127.0.0.1"
    port: int = 7777
    name: str = "Atlas"
    lifetime_s: int = 21600
    server_name: str = "terra"
    password: str = ""
    user: str = ""
    dotnet: str = field(default_factory=default_dotnet)
    body_dll: Path = field(default_factory=default_body_dll)
    cwd: Optional[Path] = None
    extra_args: tuple[str, ...] = ()


class ProtocolBody:
    """Own one protocol-bot subprocess and expose observe/send_command/close."""

    _NOISY_PREFIXES = (
        "[Map]",
        "[cmd]",
        "[压测]",
        "[Bot] 收到包",
        "[Bot] 已发送",
        "[Bot] 已请求",
        "[Bot] 已排空",
    )

    def __init__(
        self,
        config: Optional[BodyConfig] = None,
        *,
        on_line: Optional[Callable[[str], None]] = None,
    ) -> None:
        self.config = config or BodyConfig()
        self._on_line = on_line
        self._proc: Optional[subprocess.Popen[str]] = None
        self._reader: Optional[threading.Thread] = None
        self._cond = threading.Condition()
        self._lines: deque[str] = deque(maxlen=600)
        self._events: deque[str] = deque(maxlen=60)
        self._state: Optional[dict] = None
        self._state_time: float = 0.0
        self._joined: bool = False
        self._closed: bool = False

    # ------------------------------------------------------------------ lifecycle
    def build_command(self) -> list[str]:
        c = self.config
        dll = Path(c.body_dll)
        args = [
            str(c.dotnet),
            str(dll),
            "--bots",
            "1",
            "--sec",
            str(int(c.lifetime_s)),
            "--host",
            c.host,
            "--port",
            str(int(c.port)),
            "--name",
            c.name,
            "--server",
            c.server_name,
            "--walk",
            "0",
            "--attack",
            "0",
            "--mine",
            "0",
            "--chat",
            "0",
        ]
        if c.user:
            args += ["--user", c.user]
        if c.password:
            args += ["--pass", c.password]
        args += list(c.extra_args)
        return args

    def start(self, timeout: float = 25.0) -> None:
        if self._proc is not None:
            raise BodyError("body already started")
        dll = Path(self.config.body_dll)
        if not dll.is_file():
            raise BodyError(
                f"body assembly not found: {dll}. Build it with: "
                "dotnet build body/terraria-bot.csproj -c Release"
            )
        cwd = Path(self.config.cwd) if self.config.cwd else dll.parent
        env = dict(os.environ)
        env.setdefault("DOTNET_CLI_TELEMETRY_OPTOUT", "1")
        env.setdefault("DOTNET_NOLOGO", "1")
        try:
            self._proc = subprocess.Popen(
                self.build_command(),
                cwd=str(cwd),
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                text=True,
                encoding="utf-8",
                errors="replace",
                bufsize=1,
                env=env,
            )
        except OSError as exc:
            raise BodyError(f"could not start protocol body: {exc}") from exc
        self._closed = False
        self._reader = threading.Thread(
            target=self._reader_loop, name="terra-protocol-body", daemon=True
        )
        self._reader.start()

        deadline = time.monotonic() + timeout
        failure: Optional[str] = None
        with self._cond:
            while True:
                if self._joined and self._state is not None:
                    return
                proc = self._proc
                if proc is not None and proc.poll() is not None:
                    failure = f"protocol body exited during startup:\n{self._tail_locked()}"
                    break
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    failure = f"timed out waiting for protocol body:\n{self._tail_locked()}"
                    break
                self._cond.wait(min(0.25, remaining))
        if failure is not None:
            self._force_stop()
            raise BodyError(failure)

    def _reader_loop(self) -> None:
        proc = self._proc
        if proc is None or proc.stdout is None:
            return
        try:
            for raw in proc.stdout:
                line = raw.rstrip("\r\n")
                self._handle_line(line)
        finally:
            with self._cond:
                self._cond.notify_all()

    def _handle_line(self, line: str) -> None:
        if self._on_line is not None:
            try:
                self._on_line(line)
            except Exception:
                pass
        with self._cond:
            self._lines.append(line)
            if line.startswith("STATE:"):
                try:
                    payload = json.loads(line[len("STATE:") :].strip())
                except (ValueError, TypeError):
                    payload = None
                if isinstance(payload, dict):
                    self._state = payload
                    self._state_time = time.monotonic()
            else:
                if "成功进入世界" in line:
                    self._joined = True
                if not line.startswith(self._NOISY_PREFIXES):
                    text = line.strip()
                    # Pickup and heartbeat lines are frequent panel chatter; the
                    # STATE snapshot already carries inventory / life / position.
                    if "🧺" in text or "存活 " in text:
                        pass
                    elif text:
                        self._events.append(text[:300])
            self._cond.notify_all()

    @property
    def is_running(self) -> bool:
        proc = self._proc
        return proc is not None and proc.poll() is None

    # ------------------------------------------------------------------ observe / command
    def observe(self, *, wait: float = 0.0, timeout: float = 3.2) -> dict:
        """Return the latest body snapshot and drain the event buffer.

        ``wait`` > 0 waits for a *new* STATE line (the body emits one every two
        seconds) up to ``timeout`` seconds.  The returned ``state_age_seconds``
        lets the caller judge how fresh the snapshot is.
        """
        with self._cond:
            proc = self._proc
            if proc is None:
                raise BodyError("protocol body is not started")
            if proc.poll() is not None:
                raise BodyError(f"protocol body exited:\n{self._tail_locked()}")
            if not self._joined or self._state is None:
                raise BodyError("protocol body is not connected yet")
            if wait > 0:
                before = self._state_time
                deadline = time.monotonic() + timeout
                while self._state_time <= before and proc.poll() is None:
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        break
                    self._cond.wait(min(0.2, remaining))
            if proc.poll() is not None:
                raise BodyError(f"protocol body exited:\n{self._tail_locked()}")
            state = copy.deepcopy(self._state)
            events = list(self._events)
            self._events.clear()
            age = max(0.0, time.monotonic() - self._state_time)
        return {
            "connected": True,
            "state": state,
            "state_age_seconds": round(age, 2),
            "events": events,
        }

    def send_command(self, command: str) -> None:
        """Send one body command, addressed to this bot's stdin handler."""
        command = " ".join(command.strip().splitlines()).strip()
        if not command:
            raise BodyError("empty command")
        with self._cond:
            proc = self._proc
            if proc is None or proc.poll() is not None:
                raise BodyError(f"protocol body is not running:\n{self._tail_locked()}")
            if not self._joined:
                raise BodyError("protocol body is not connected yet")
            assert proc.stdin is not None
            try:
                proc.stdin.write(f"{self.config.name} {command}\n")
                proc.stdin.flush()
            except (BrokenPipeError, OSError, ValueError) as exc:
                raise BodyError(f"could not send command to body: {exc}") from exc

    # ------------------------------------------------------------------ shutdown
    def _force_stop(self) -> None:
        proc = self._proc
        if proc is None:
            return
        if proc.poll() is None:
            try:
                proc.terminate()
            except OSError:
                pass
            try:
                proc.wait(timeout=2.0)
            except subprocess.TimeoutExpired:
                try:
                    proc.kill()
                except OSError:
                    pass
                try:
                    proc.wait(timeout=1.5)
                except subprocess.TimeoutExpired:
                    pass

    def close(self, graceful_timeout: float = 3.0) -> None:
        """Ask the body to quit, then terminate it if necessary."""
        proc = self._proc
        if proc is None:
            return
        with self._cond:
            already_closed = self._closed
            alive = proc.poll() is None
            joined = self._joined
            self._closed = True
        if alive and joined and not already_closed:
            try:
                assert proc.stdin is not None
                proc.stdin.write(f"{self.config.name} quit\n")
                proc.stdin.flush()
                proc.wait(timeout=graceful_timeout)
            except Exception:
                pass
        if proc.poll() is None:
            self._force_stop()
        for stream in (proc.stdin, proc.stdout):
            try:
                if stream is not None:
                    stream.close()
            except Exception:
                pass
        reader = self._reader
        if reader is not None and reader.is_alive() and reader is not threading.current_thread():
            reader.join(timeout=1.5)

    def _tail_locked(self, n: int = 18) -> str:
        return "\n".join(list(self._lines)[-n:])

    def recent_lines(self, n: int = 20) -> list[str]:
        with self._cond:
            return list(self._lines)[-n:]

    def __enter__(self) -> "ProtocolBody":
        self.start()
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.close()
