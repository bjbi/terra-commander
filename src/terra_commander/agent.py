"""The commander loop: LLM chooses tools, tools drive the protocol body."""

from __future__ import annotations

import copy
import json
from dataclasses import dataclass, field
from typing import Any, Callable, Optional, Protocol

from .body import ProtocolBody
from .tools import CommanderTools


class LLMClient(Protocol):
    def complete(self, messages: list[dict], tools: Optional[list[dict]] = None) -> dict: ...


SYSTEM_PROMPT = """你是 TerraCommander 的上层指挥官。你不能直接按键；你通过工具指挥一个无头协议 Bot（“身体”）在泰拉瑞亚服务器里行动。

工作循环：
1. 先调用 observe 看清当前状态（mode、坐标 x/y、tileX/tileY、血量 life/maxLife、背包 inv、附近 NPC/玩家/掉落、最近 events）。
2. 把目标拆成小步，每次只做一个明确动作（mine / attack / walk / move / pickup / follow / say / wait / stop）。
3. 动作后必须用 wait 和 observe 检查实际结果：坐标、mode、target、背包或 events 是否真的变化。不要把“命令已发送”当成“任务已完成”。
4. mine / attack / walk / pickup / follow 是持续模式，会一直进行；达到目的、卡住、出现意外或血量危险时必须调用 stop。move 是按时长开环移动，可能需要 observe 确认有没有被地形挡住。
5. 工具返回 ok=false、超时或没有预期变化时，根据证据换方法或如实汇报，不要盲目重复同一调用。
6. 这是用户自己的私服：保持克制，不攻击其他玩家，不做与目标无关的大范围破坏或刷物品；只执行目标需要的最小动作，结束后让 Bot 停下并汇报观察到的证据（坐标/模式/事件/仍存在的问题）。
7. 最终回答用简洁中文：说明做了什么、验证到什么结果、Bot 当前是否已停止。"""


@dataclass
class AgentResult:
    final_message: str
    steps: int
    stopped_reason: str = "final_answer"
    transcript: list[dict] = field(default_factory=list)


class CommanderAgent:
    """A small, strict tool-calling loop.

    Parameters are deliberately simple so the orchestration is easy to test
    with a scripted fake LLM: any object with ``complete(messages, tools)``
    works.
    """

    def __init__(
        self,
        llm: LLMClient,
        tools: CommanderTools,
        *,
        max_steps: int = 12,
        system_prompt: str = SYSTEM_PROMPT,
        on_event: Optional[Callable[[str, dict], None]] = None,
    ) -> None:
        self.llm = llm
        self.tools = tools
        self.max_steps = max(1, int(max_steps))
        self.system_prompt = system_prompt
        self._on_event = on_event

    def _emit(self, kind: str, data: dict) -> None:
        if self._on_event is not None:
            try:
                self._on_event(kind, data)
            except Exception:
                pass

    def run(self, goal: str) -> AgentResult:
        goal = goal.strip()
        if not goal:
            raise ValueError("goal must not be empty")
        messages: list[dict] = [
            {"role": "system", "content": self.system_prompt},
            {"role": "user", "content": goal},
        ]
        tool_defs = self.tools.definitions()
        last_assistant_text = ""
        for step in range(1, self.max_steps + 1):
            response = self.llm.complete(copy.deepcopy(messages), tool_defs)
            if not isinstance(response, dict):
                raise TypeError("LLM response message must be a dict")
            content = response.get("content")
            if content is not None and not isinstance(content, str):
                content = json.dumps(content, ensure_ascii=False)
            tool_calls = response.get("tool_calls") or []
            if content:
                last_assistant_text = content
                self._emit("assistant", {"step": step, "content": content})

            if not tool_calls:
                final = content or last_assistant_text or "（模型没有返回内容）"
                messages.append({"role": "assistant", "content": final})
                self._emit("final", {"step": step, "content": final})
                return AgentResult(final, step, "final_answer", messages)

            normalised_calls: list[dict] = []
            for index, raw_call in enumerate(tool_calls):
                if not isinstance(raw_call, dict):
                    raw_call = {}
                call_id = raw_call.get("id") or f"call_{step}_{index}"
                fn = raw_call.get("function") if isinstance(raw_call.get("function"), dict) else {}
                fn_name = str(fn.get("name") or "")
                fn_args = fn.get("arguments", "{}")
                if not isinstance(fn_args, str):
                    fn_args = json.dumps(fn_args, ensure_ascii=False)
                normalised_calls.append(
                    {
                        "id": call_id,
                        "type": raw_call.get("type") or "function",
                        "function": {"name": fn_name, "arguments": fn_args},
                    }
                )
            assistant_message: dict[str, Any] = {
                "role": "assistant",
                "content": content if content is not None else None,
                "tool_calls": normalised_calls,
            }
            messages.append(assistant_message)

            for call in normalised_calls:
                call_id = call["id"]
                name = call["function"]["name"]
                raw_args = call["function"]["arguments"]
                self._emit("tool_call", {"step": step, "id": call_id, "name": name, "arguments": raw_args})
                if not name:
                    result = json.dumps({"ok": False, "error": "missing function name"}, ensure_ascii=False)
                else:
                    result = self.tools.execute(name, raw_args)
                messages.append({"role": "tool", "tool_call_id": call_id, "name": name, "content": result})
                self._emit("tool_result", {"step": step, "id": call_id, "name": name, "content": result})

        final = last_assistant_text or "达到最大步数，任务尚未确认完成。"
        self._emit("final", {"step": self.max_steps, "content": final})
        return AgentResult(final, self.max_steps, "max_steps", messages)
