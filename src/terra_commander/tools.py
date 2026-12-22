"""Tools the LLM commander can call to drive the protocol body."""

from __future__ import annotations

import json
import time
from typing import Any, Callable, Optional

from .body import BodyError, ProtocolBody


class ToolError(ValueError):
    """Invalid tool arguments or a rejected body operation."""


DIRECTION_COMMANDS = {
    "down": "向下",
    "left": "左",
    "right": "右",
    "down_left": "左下",
    "down_right": "右下",
}


def _fn(name: str, description: str, properties: Optional[dict] = None, required: Optional[list[str]] = None) -> dict:
    return {
        "type": "function",
        "function": {
            "name": name,
            "description": description,
            "parameters": {
                "type": "object",
                "properties": properties or {},
                "required": required or [],
                "additionalProperties": False,
            },
        },
    }


class CommanderTools:
    """Executes LLM tool calls against a :class:`ProtocolBody`.

    Every method returns a JSON string (``{"ok": true, ...}`` or
    ``{"ok": false, "error": "..."}``) so it can be fed straight back to the
    model as a ``tool`` message.
    """

    def __init__(
        self,
        body: ProtocolBody,
        *,
        allow_teleport: bool = False,
        sleep: Callable[[float], None] = time.sleep,
    ) -> None:
        self.body = body
        self.allow_teleport = allow_teleport
        self._sleep = sleep

    # ------------------------------------------------------------------ schemas
    def definitions(self) -> list[dict]:
        tools = [
            _fn(
                "observe",
                "Read the latest structured snapshot from the protocol body: mode, pixel/tile position, "
                "life, inventory, nearby NPCs/players/items, plus event lines logged since the last observe. "
                "Call this first and after every action.",
            ),
            _fn(
                "mine",
                "Start continuous mining. direction=down digs a shaft under the bot; left/right/down_left/"
                "down_right tunnel sideways. This is a persistent mode: it keeps running until stop or "
                "another mode command. Use wait then observe to check progress.",
                {
                    "direction": {
                        "type": "string",
                        "enum": ["down", "left", "right", "down_left", "down_right"],
                        "description": "Mining direction.",
                    }
                },
                ["direction"],
            ),
            _fn(
                "attack",
                "Start the body's automatic combat mode: it hunts nearby hostile NPCs by itself. "
                "Persistent mode; stop it when the area is clear or life is low. Experimental on 1.4.6.2.",
            ),
            _fn(
                "walk",
                "Start casual wandering (body picks direction on its own). Persistent mode; stop when done.",
            ),
            _fn(
                "move",
                "Walk in one direction for a fixed number of seconds (open-loop; the body may be blocked by terrain).",
                {
                    "direction": {"type": "string", "enum": ["left", "right"]},
                    "seconds": {"type": "number", "minimum": 0.5, "maximum": 15},
                },
                ["direction", "seconds"],
            ),
            _fn(
                "pickup",
                "Ask the body to walk and pick up nearby dropped items. Persistent mode.",
            ),
            _fn(
                "follow",
                "Follow another player by name. Persistent mode; stop when no longer needed.",
                {"player": {"type": "string", "description": "Exact in-game player name."}},
                ["player"],
            ),
            _fn(
                "stop",
                "Stop the current mode immediately (mining, attacking, walking, following, moving). "
                "Always call this when a task is finished, blocked, or the bot is in danger.",
            ),
            _fn(
                "say",
                "Send a short plain-text chat message to the server from the bot.",
                {"message": {"type": "string", "maxLength": 240}},
                ["message"],
            ),
            _fn(
                "wait",
                "Do nothing for a few seconds while the body keeps acting, then return a fresh snapshot. "
                "Use this after starting a persistent mode before observing again.",
                {"seconds": {"type": "number", "minimum": 0.2, "maximum": 30}},
                ["seconds"],
            ),
        ]
        if self.allow_teleport:
            tools.append(
                _fn(
                    "goto",
                    "CHEAT: teleport the bot to pixel coordinates (the protocol body sends a client-authoritative "
                    "position). Only available with --allow-teleport on your own private server.",
                    {
                        "x": {"type": "integer", "minimum": 0, "maximum": 100000000},
                        "y": {"type": "integer", "minimum": 0, "maximum": 100000000},
                    },
                    ["x", "y"],
                )
            )
        return tools

    # ------------------------------------------------------------------ dispatch
    def execute(self, name: str, arguments: Any = None) -> str:
        try:
            args = self._normalise_args(arguments)
            payload = self._dispatch(name, args)
            if "ok" not in payload:
                payload = {"ok": True, **payload}
            return json.dumps(payload, ensure_ascii=False)
        except (ToolError, BodyError) as exc:
            return json.dumps({"ok": False, "error": str(exc)}, ensure_ascii=False)

    @staticmethod
    def _normalise_args(arguments: Any) -> dict:
        if arguments is None:
            return {}
        if isinstance(arguments, dict):
            return arguments
        if isinstance(arguments, str):
            text = arguments.strip()
            if not text:
                return {}
            try:
                parsed = json.loads(text)
            except ValueError as exc:
                raise ToolError(f"arguments are not valid JSON: {exc}") from exc
            if not isinstance(parsed, dict):
                raise ToolError("arguments must be a JSON object")
            return parsed
        raise ToolError("arguments must be a JSON object")

    @staticmethod
    def _no_extra(args: dict, allowed: set[str]) -> None:
        extra = set(args) - allowed
        if extra:
            raise ToolError(f"unexpected argument(s): {', '.join(sorted(extra))}")

    @staticmethod
    def _number(value: Any, field: str) -> float:
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            raise ToolError(f"{field} must be a number")
        return float(value)

    def _dispatch(self, name: str, args: dict) -> dict:
        if name == "observe":
            self._no_extra(args, set())
            return self.body.observe()
        if name == "wait":
            self._no_extra(args, {"seconds"})
            if "seconds" not in args:
                raise ToolError("seconds is required")
            seconds = self._number(args["seconds"], "seconds")
            if not 0.2 <= seconds <= 30.0:
                raise ToolError("seconds must be between 0.2 and 30")
            self._sleep(seconds)
            snapshot = self.body.observe(wait=0.01, timeout=3.0)
            snapshot["waited_seconds"] = seconds
            return snapshot
        if name == "say":
            self._no_extra(args, {"message"})
            message = args.get("message")
            if not isinstance(message, str):
                raise ToolError("message must be a string")
            message = " ".join(message.split())
            if not message:
                raise ToolError("message must not be empty")
            if len(message) > 240:
                raise ToolError("message must be at most 240 characters")
            self.body.send_command(f"say {message}")
            return {"sent": message}
        if name == "mine":
            self._no_extra(args, {"direction"})
            direction = args.get("direction")
            if direction not in DIRECTION_COMMANDS:
                raise ToolError(
                    "direction must be one of: " + ", ".join(DIRECTION_COMMANDS)
                )
            command = f"挖矿 {DIRECTION_COMMANDS[direction]}"
            self.body.send_command(command)
            return {"mode": "mine", "direction": direction, "note": "persistent mode; call wait then observe"}
        if name == "attack":
            self._no_extra(args, set())
            self.body.send_command("攻击")
            return {"mode": "attack", "note": "persistent mode; call wait then observe"}
        if name == "walk":
            self._no_extra(args, set())
            self.body.send_command("散步")
            return {"mode": "walk", "note": "persistent mode"}
        if name == "pickup":
            self._no_extra(args, set())
            self.body.send_command("拾取")
            return {"mode": "pickup", "note": "persistent mode"}
        if name == "stop":
            self._no_extra(args, set())
            self.body.send_command("停止")
            return {"mode": "idle", "note": "stop requested"}
        if name == "move":
            self._no_extra(args, {"direction", "seconds"})
            direction = args.get("direction")
            if direction not in ("left", "right"):
                raise ToolError("direction must be 'left' or 'right'")
            if "seconds" not in args:
                raise ToolError("seconds is required")
            seconds = self._number(args["seconds"], "seconds")
            if not 0.5 <= seconds <= 15.0:
                raise ToolError("seconds must be between 0.5 and 15")
            word = "向左走" if direction == "left" else "向右走"
            self.body.send_command(f"{word} {seconds:g}")
            return {"mode": "move", "direction": direction, "seconds": seconds}
        if name == "follow":
            self._no_extra(args, {"player"})
            player = args.get("player")
            if not isinstance(player, str):
                raise ToolError("player must be a string")
            player = " ".join(player.split())
            if not player or len(player) > 32:
                raise ToolError("player must be a non-empty name of at most 32 characters")
            self.body.send_command(f"跟随 {player}")
            return {"mode": "follow", "player": player}
        if name == "goto":
            if not self.allow_teleport:
                raise ToolError("goto is disabled; start the commander with --allow-teleport to expose it")
            self._no_extra(args, {"x", "y"})
            coords = []
            for key in ("x", "y"):
                value = args.get(key)
                if isinstance(value, bool) or not isinstance(value, int):
                    raise ToolError(f"{key} must be an integer")
                if not 0 <= value <= 100_000_000:
                    raise ToolError(f"{key} is out of range")
                coords.append(value)
            self.body.send_command(f"goto {coords[0]} {coords[1]}")
            return {"mode": "teleport", "x": coords[0], "y": coords[1]}
        raise ToolError(f"unknown tool: {name}")
