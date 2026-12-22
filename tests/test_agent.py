from __future__ import annotations

import json
import unittest

from terra_commander.agent import CommanderAgent
from terra_commander.tools import CommanderTools

from tests.helpers import FakeBody, ScriptedLLM, tool_call


class CommanderAgentTests(unittest.TestCase):
    def make_agent(self, turns, body=None, max_steps=8, events=None):
        self.body = body or FakeBody()
        self.llm = ScriptedLLM(turns)
        self.tools = CommanderTools(self.body, sleep=lambda _: None)
        self.agent = CommanderAgent(
            self.llm,
            self.tools,
            max_steps=max_steps,
            on_event=(lambda kind, data: events.append((kind, data))) if events is not None else None,
        )
        return self.agent

    def test_observe_then_mine_then_final(self):
        turns = [
            {"role": "assistant", "content": "", "tool_calls": [tool_call("observe")]},
            {"role": "assistant", "content": "", "tool_calls": [tool_call("mine", {"direction": "down"})]},
            {"role": "assistant", "content": "已开始向下挖矿。"},
        ]
        agent = self.make_agent(turns)
        result = agent.run("测试：先观察，再向下挖矿")
        self.assertEqual(result.stopped_reason, "final_answer")
        self.assertEqual(result.steps, 3)
        self.assertEqual(result.final_message, "已开始向下挖矿。")
        self.assertEqual(len(self.llm.calls), 3)
        self.assertEqual(self.body.sent, ["挖矿 向下"])

        roles = [m["role"] for m in result.transcript]
        self.assertEqual(
            roles,
            ["system", "user", "assistant", "tool", "assistant", "tool", "assistant"],
        )
        observe_result = json.loads(result.transcript[3]["content"])
        self.assertTrue(observe_result["ok"])
        self.assertEqual(result.transcript[3]["tool_call_id"], "call_observe")
        self.assertEqual(result.transcript[4]["tool_calls"][0]["id"], "call_mine")
        mine_result = json.loads(result.transcript[5]["content"])
        self.assertTrue(mine_result["ok"])
        self.assertEqual(mine_result["mode"], "mine")
        # Tool definitions are offered on every turn.
        self.assertTrue(any(t["function"]["name"] == "observe" for t in self.llm.calls[0]["tools"]))

    def test_multiple_tool_calls_in_one_turn_keep_message_order(self):
        turns = [
            {
                "role": "assistant",
                "content": "",
                "tool_calls": [
                    tool_call("say", {"message": "hi"}, "c1"),
                    tool_call("stop", {}, "c2"),
                ],
            },
            {"role": "assistant", "content": "done"},
        ]
        agent = self.make_agent(turns, max_steps=2)
        result = agent.run("say hi and stop")
        self.assertEqual(result.stopped_reason, "final_answer")
        self.assertEqual(self.body.sent, ["say hi", "停止"])
        tool_msgs = [m for m in result.transcript if m["role"] == "tool"]
        self.assertEqual([m["tool_call_id"] for m in tool_msgs], ["c1", "c2"])
        self.assertEqual([m["name"] for m in tool_msgs], ["say", "stop"])

    def test_invalid_tool_arguments_are_returned_to_model_for_recovery(self):
        turns = [
            {"role": "assistant", "content": "", "tool_calls": [tool_call("mine", {"direction": "up"})]},
            {"role": "assistant", "content": "", "tool_calls": [tool_call("mine", {"direction": "down"})]},
            {"role": "assistant", "content": "已改为向下。"},
        ]
        agent = self.make_agent(turns)
        result = agent.run("dig down")
        self.assertEqual(self.body.sent, ["挖矿 向下"])
        tool_msgs = [m for m in result.transcript if m["role"] == "tool"]
        first = json.loads(tool_msgs[0]["content"])
        self.assertFalse(first["ok"])
        self.assertIn("direction", first["error"])
        self.assertTrue(json.loads(tool_msgs[1]["content"])["ok"])

    def test_reasoning_content_is_not_echoed_back_to_provider(self):
        turns = [
            {
                "role": "assistant",
                "content": None,
                "reasoning_content": "private chain of thought",
                "tool_calls": [tool_call("observe")],
            },
            {"role": "assistant", "content": "ok"},
        ]
        agent = self.make_agent(turns)
        result = agent.run("observe")
        assistant_tool_turn = result.transcript[2]
        self.assertNotIn("reasoning_content", assistant_tool_turn)
        self.assertIsNone(assistant_tool_turn["content"])

    def test_max_steps_stops_runaway_loop(self):
        turns = [{"role": "assistant", "content": "", "tool_calls": [tool_call("observe")]}]
        agent = self.make_agent(turns, max_steps=1)
        result = agent.run("loop forever")
        self.assertEqual(result.stopped_reason, "max_steps")
        self.assertEqual(result.steps, 1)
        self.assertEqual(len(self.llm.calls), 1)

    def test_events_are_emitted_for_ui(self):
        events = []
        turns = [
            {"role": "assistant", "content": "", "tool_calls": [tool_call("stop")]},
            {"role": "assistant", "content": "停了"},
        ]
        agent = self.make_agent(turns, events=events)
        agent.run("stop")
        kinds = [k for k, _ in events]
        self.assertEqual(kinds, ["tool_call", "tool_result", "assistant", "final"])

    def test_empty_goal_rejected(self):
        agent = self.make_agent([{"role": "assistant", "content": "x"}])
        with self.assertRaises(ValueError):
            agent.run("   ")


if __name__ == "__main__":
    unittest.main()
