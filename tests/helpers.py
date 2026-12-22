"""Shared test doubles: no network, no Terraria server, no real model needed."""

from __future__ import annotations

import copy


class FakeBody:
    def __init__(self):
        self.sent: list[str] = []
        self.observe_calls: list[dict] = []
        self.snapshots: list[dict] = []

    def send_command(self, command: str) -> None:
        self.sent.append(command)

    def observe(self, *, wait: float = 0.0, timeout: float = 3.2) -> dict:
        self.observe_calls.append({"wait": wait, "timeout": timeout})
        if self.snapshots:
            return copy.deepcopy(self.snapshots.pop(0))
        return {
            "connected": True,
            "state": {"mode": "idle", "x": 100, "y": 200, "life": 100, "maxLife": 100},
            "state_age_seconds": 0.1,
            "events": [],
        }


class ScriptedLLM:
    """Returns pre-scripted assistant messages and records every call."""

    def __init__(self, turns):
        self.turns = list(turns)
        self.calls: list[dict] = []

    def complete(self, messages, tools=None):
        self.calls.append({"messages": copy.deepcopy(messages), "tools": copy.deepcopy(tools)})
        if not self.turns:
            raise AssertionError("ScriptedLLM ran out of turns")
        return copy.deepcopy(self.turns.pop(0))


def tool_call(name: str, args=None, call_id: str | None = None) -> dict:
    import json

    return {
        "id": call_id or f"call_{name}",
        "type": "function",
        "function": {"name": name, "arguments": json.dumps(args or {}, ensure_ascii=False)},
    }
