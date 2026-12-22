from __future__ import annotations

import json
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from terra_commander.llm import ChatCompletionsClient, LLMError


class _Handler(BaseHTTPRequestHandler):
    server_version = "FakeLLM/1.0"

    def log_message(self, fmt, *args):  # silence test output
        return

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        body = self.rfile.read(length)
        record = {
            "path": self.path,
            "authorization": self.headers.get("Authorization"),
            "body": json.loads(body.decode("utf-8")),
        }
        self.server.records.append(record)  # type: ignore[attr-defined]
        queue = self.server.responses  # type: ignore[attr-defined]
        status, payload = queue.pop(0)
        raw = payload if isinstance(payload, bytes) else json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)


class ChatCompletionsClientTests(unittest.TestCase):
    def setUp(self):
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), _Handler)
        self.server.records = []  # type: ignore[attr-defined]
        self.server.responses = []  # type: ignore[attr-defined]
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.base = f"http://127.0.0.1:{self.server.server_address[1]}"
        self.sleeps = []

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=2)

    def client(self, **kwargs):
        params = dict(
            base_url=self.base + "/v1/",
            model="fake-model",
            api_key="test-key",
            max_retries=1,
            retry_backoff=0.5,
            sleep=self.sleeps.append,
        )
        params.update(kwargs)
        return ChatCompletionsClient(**params)

    def test_sends_tools_and_parses_tool_calls(self):
        message = {
            "role": "assistant",
            "content": None,
            "tool_calls": [
                {
                    "id": "call_1",
                    "type": "function",
                    "function": {"name": "observe", "arguments": "{}"},
                }
            ],
        }
        self.server.responses.append((200, {"choices": [{"message": message}]}))  # type: ignore[attr-defined]
        tools = [{"type": "function", "function": {"name": "observe", "parameters": {"type": "object"}}}]
        out = self.client().complete([{"role": "user", "content": "hi"}], tools)
        self.assertEqual(out, message)
        rec = self.server.records[0]  # type: ignore[attr-defined]
        self.assertEqual(rec["path"], "/v1/chat/completions")
        self.assertEqual(rec["authorization"], "Bearer test-key")
        self.assertEqual(rec["body"]["model"], "fake-model")
        self.assertEqual(rec["body"]["tools"], tools)
        self.assertEqual(rec["body"]["tool_choice"], "auto")
        self.assertEqual(rec["body"]["temperature"], 0.2)

    def test_accepts_full_endpoint_and_no_api_key(self):
        self.server.responses.append((200, {"choices": [{"message": {"role": "assistant", "content": "ok"}}]}))  # type: ignore[attr-defined]
        c = self.client(base_url=self.base + "/v1/chat/completions", api_key="", temperature=None)
        out = c.complete([{"role": "user", "content": "hi"}])
        self.assertEqual(out["content"], "ok")
        rec = self.server.records[0]  # type: ignore[attr-defined]
        self.assertEqual(rec["path"], "/v1/chat/completions")
        self.assertIsNone(rec["authorization"])
        self.assertNotIn("temperature", rec["body"])
        self.assertNotIn("tools", rec["body"])

    def test_retries_429_then_succeeds(self):
        self.server.responses.extend(  # type: ignore[attr-defined]
            [
                (429, {"error": {"message": "slow down"}}),
                (200, {"choices": [{"message": {"role": "assistant", "content": "ok"}}]}),
            ]
        )
        out = self.client().complete([{"role": "user", "content": "hi"}])
        self.assertEqual(out["content"], "ok")
        self.assertEqual(len(self.server.records), 2)  # type: ignore[attr-defined]
        self.assertEqual(len(self.sleeps), 1)

    def test_401_raises_without_retry(self):
        self.server.responses.append((401, {"error": {"message": "bad key"}}))  # type: ignore[attr-defined]
        with self.assertRaises(LLMError) as ctx:
            self.client().complete([{"role": "user", "content": "hi"}])
        self.assertIn("401", str(ctx.exception))
        self.assertEqual(len(self.server.records), 1)  # type: ignore[attr-defined]

    def test_non_json_response_raises(self):
        self.server.responses.append((200, b"<html>gateway</html>"))  # type: ignore[attr-defined]
        with self.assertRaises(LLMError):
            self.client().complete([{"role": "user", "content": "hi"}])

    def test_missing_choices_raises(self):
        self.server.responses.append((200, {"error": {"message": "quota"}}))  # type: ignore[attr-defined]
        with self.assertRaises(LLMError):
            self.client().complete([{"role": "user", "content": "hi"}])


if __name__ == "__main__":
    unittest.main()
