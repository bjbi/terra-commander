"""Opt-in end-to-end test against a real Terraria 1.4.6.2 server.

Skipped by default. To run it, start a disposable test server (not your main
world) and point the body at it, e.g.:

    TERRA_LIVE_TEST=1 TERRA_LIVE_PORT=7778 TERRA_DOTNET=... python -m unittest tests.test_live_smoke -v
"""

from __future__ import annotations

import json
import os
import unittest

from terra_commander.agent import CommanderAgent
from terra_commander.body import BodyConfig, ProtocolBody, default_body_dll, default_dotnet
from terra_commander.tools import CommanderTools

from tests.helpers import ScriptedLLM, tool_call


@unittest.skipUnless(os.environ.get("TERRA_LIVE_TEST") == "1", "live smoke test disabled (set TERRA_LIVE_TEST=1)")
class LiveSmokeTests(unittest.TestCase):
    def test_observe_say_mine_wait_stop(self):
        port = int(os.environ.get("TERRA_LIVE_PORT", "7778"))
        name = os.environ.get("TERRA_LIVE_BOT_NAME", "SmokeBot")
        config = BodyConfig(
            host="127.0.0.1",
            port=port,
            name=name,
            lifetime_s=90,
            dotnet=os.environ.get("TERRA_DOTNET", default_dotnet()),
            body_dll=default_body_dll(),
        )
        body = ProtocolBody(config)
        body.start(timeout=30)
        try:
            tools = CommanderTools(body)
            turns = [
                {"role": "assistant", "content": "", "tool_calls": [tool_call("observe", call_id="c1")]},
                {
                    "role": "assistant",
                    "content": "",
                    "tool_calls": [
                        tool_call("say", {"message": "terra-commander smoke test"}, "c2"),
                        tool_call("mine", {"direction": "down"}, "c3"),
                    ],
                },
                {"role": "assistant", "content": "", "tool_calls": [tool_call("wait", {"seconds": 8}, "c4")]},
                {"role": "assistant", "content": "", "tool_calls": [tool_call("observe", call_id="c5")]},
                {"role": "assistant", "content": "", "tool_calls": [tool_call("stop", call_id="c6")]},
                {"role": "assistant", "content": "", "tool_calls": [tool_call("wait", {"seconds": 2}, "c7")]},
                {"role": "assistant", "content": "", "tool_calls": [tool_call("observe", call_id="c8")]},
                {"role": "assistant", "content": "已向下挖矿并停止。"},
            ]
            llm = ScriptedLLM(turns)
            agent = CommanderAgent(llm, tools, max_steps=10)
            result = agent.run("向服务器打个招呼，向下挖矿 8 秒，然后停止并检查状态")
            self.assertEqual(result.stopped_reason, "final_answer")

            tool_messages = [m for m in result.transcript if m["role"] == "tool"]
            names = [m["name"] for m in tool_messages]
            self.assertEqual(names, ["observe", "say", "mine", "wait", "observe", "stop", "wait", "observe"])
            parsed = [json.loads(m["content"]) for m in tool_messages]
            self.assertTrue(all(p.get("ok") for p in parsed), parsed)

            start_state = parsed[0]["state"]
            mid_state = parsed[4]["state"]
            end_state = parsed[7]["state"]
            self.assertEqual(start_state["name"], name)
            self.assertIn("nearbyNpcs", mid_state)
            self.assertIn("nearbyPlayers", mid_state)
            self.assertIn("nearbyItems", mid_state)
            # The body reports pixel coordinates; digging down must increase y.
            self.assertGreater(
                mid_state["y"],
                start_state["y"] + 16,
                f"expected downward progress, start={start_state}, mid={mid_state}",
            )
            self.assertEqual(end_state["mode"], "idle", end_state)
            progress_events = " ".join(parsed[3].get("events", []))
            self.assertTrue(
                any(marker in progress_events for marker in ("挖矿", "下挖", "KillTile")),
                f"expected mining events, got: {progress_events[:500]}",
            )
        finally:
            body.close()


if __name__ == "__main__":
    unittest.main()
