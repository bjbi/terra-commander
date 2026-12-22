from __future__ import annotations

import json
import unittest

from terra_commander.tools import DIRECTION_COMMANDS, CommanderTools

from tests.helpers import FakeBody


class CommanderToolsTests(unittest.TestCase):
    def setUp(self):
        self.body = FakeBody()
        self.sleeps: list[float] = []
        self.tools = CommanderTools(self.body, sleep=self.sleeps.append)

    def call(self, name, args=None):
        return json.loads(self.tools.execute(name, args if args is not None else {}))

    def test_tool_schemas_hide_teleport_by_default(self):
        names = [t["function"]["name"] for t in self.tools.definitions()]
        self.assertIn("observe", names)
        self.assertIn("mine", names)
        self.assertIn("stop", names)
        self.assertNotIn("goto", names)
        goto_tools = CommanderTools(FakeBody(), allow_teleport=True)
        names2 = [t["function"]["name"] for t in goto_tools.definitions()]
        self.assertIn("goto", names2)

    def test_every_mine_direction_maps_to_body_command(self):
        for direction, chinese in DIRECTION_COMMANDS.items():
            result = self.call("mine", {"direction": direction})
            self.assertTrue(result["ok"], result)
        self.assertEqual(
            self.body.sent,
            [f"挖矿 {chinese}" for chinese in DIRECTION_COMMANDS.values()],
        )

    def test_simple_mode_commands(self):
        for name in ("attack", "walk", "pickup", "stop"):
            self.assertTrue(self.call(name)["ok"])
        self.assertEqual(self.body.sent, ["攻击", "散步", "拾取", "停止"])

    def test_move_maps_left_right_and_validates_seconds(self):
        self.assertTrue(self.call("move", {"direction": "left", "seconds": 2.5})["ok"])
        self.assertTrue(self.call("move", {"direction": "right", "seconds": 1})["ok"])
        self.assertEqual(self.body.sent, ["向左走 2.5", "向右走 1"])
        bad = self.call("move", {"direction": "left", "seconds": 100})
        self.assertFalse(bad["ok"])
        bad = self.call("move", {"direction": "up", "seconds": 1})
        self.assertFalse(bad["ok"])
        bad = self.call("move", {"direction": "left", "seconds": True})
        self.assertFalse(bad["ok"])
        self.assertEqual(len(self.body.sent), 2)

    def test_say_is_single_line_and_bounded(self):
        ok = self.call("say", {"message": "hello\nworld  from terra"})
        self.assertTrue(ok["ok"])
        self.assertEqual(self.body.sent, ["say hello world from terra"])
        self.assertFalse(self.call("say", {"message": "  "})["ok"])
        self.assertFalse(self.call("say", {"message": "x" * 241})["ok"])

    def test_follow_and_goto(self):
        self.assertTrue(self.call("follow", {"player": "Alice"})["ok"])
        self.assertEqual(self.body.sent, ["跟随 Alice"])
        denied = self.call("goto", {"x": 100, "y": 200})
        self.assertFalse(denied["ok"])
        self.assertIn("--allow-teleport", denied["error"])
        allowed_body = FakeBody()
        allowed = CommanderTools(allowed_body, allow_teleport=True)
        res = json.loads(allowed.execute("goto", {"x": 100, "y": 200}))
        self.assertTrue(res["ok"])
        self.assertEqual(allowed_body.sent, ["goto 100 200"])
        bad = json.loads(allowed.execute("goto", {"x": "100", "y": 200}))
        self.assertFalse(bad["ok"])

    def test_unknown_tool_extra_args_and_bad_json_are_reported(self):
        self.assertFalse(self.call("fly", {})["ok"])
        res = self.call("stop", {"force": True})
        self.assertFalse(res["ok"])
        self.assertEqual(self.body.sent, [])
        raw = self.tools.execute("mine", "{not json")
        self.assertFalse(json.loads(raw)["ok"])
        raw = self.tools.execute("mine", "[1, 2]")
        self.assertFalse(json.loads(raw)["ok"])

    def test_observe_returns_snapshot(self):
        out = self.call("observe")
        self.assertTrue(out["ok"])
        self.assertEqual(out["state"]["mode"], "idle")
        self.assertEqual(self.body.sent, [])

    def test_wait_sleeps_then_requests_fresh_observation(self):
        out = self.call("wait", {"seconds": 1.5})
        self.assertTrue(out["ok"])
        self.assertEqual(out["waited_seconds"], 1.5)
        self.assertEqual(self.sleeps, [1.5])
        self.assertEqual(self.body.observe_calls[-1]["wait"], 0.01)
        self.assertFalse(self.call("wait", {"seconds": 0})["ok"])
        self.assertFalse(self.call("wait", {"seconds": 31})["ok"])


if __name__ == "__main__":
    unittest.main()
