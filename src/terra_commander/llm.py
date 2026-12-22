"""Minimal OpenAI-compatible Chat Completions client (stdlib only).

Only the small subset TerraCommander needs is implemented: POST
``{base_url}/chat/completions`` with messages + tool definitions, and parsing
the assistant message (content and/or ``tool_calls``).  Retries transient
HTTP/network failures with short exponential backoff.
"""

from __future__ import annotations

import json
import ssl
import time
import urllib.error
import urllib.request
from dataclasses import dataclass
from typing import Any, Callable, Optional

try:  # Optional: ships with pip on most machines and has a fuller CA bundle on Windows.
    import certifi as _certifi
except Exception:  # pragma: no cover - depends on environment
    _certifi = None


def default_ssl_context() -> ssl.SSLContext:
    if _certifi is not None:
        try:
            return ssl.create_default_context(cafile=_certifi.where())
        except Exception:
            pass
    return ssl.create_default_context()


class LLMError(RuntimeError):
    """The language-model endpoint failed or returned an unusable response."""


@dataclass
class ChatCompletionsClient:
    base_url: str
    model: str
    api_key: str = ""
    timeout: float = 120.0
    max_retries: int = 2
    retry_backoff: float = 1.0
    temperature: Optional[float] = 0.2
    sleep: Callable[[float], None] = time.sleep
    ssl_context: Optional[ssl.SSLContext] = None

    def endpoint(self) -> str:
        base = self.base_url.strip().rstrip("/")
        if base.endswith("/chat/completions"):
            return base
        return base + "/chat/completions"

    def complete(self, messages: list[dict], tools: Optional[list[dict]] = None) -> dict:
        """Return the assistant ``message`` object from the first choice."""
        if not self.base_url:
            raise LLMError("LLM base URL is empty")
        if not self.model:
            raise LLMError("LLM model name is empty")
        body: dict[str, Any] = {"model": self.model, "messages": messages}
        if tools:
            body["tools"] = tools
            body["tool_choice"] = "auto"
        if self.temperature is not None:
            body["temperature"] = float(self.temperature)
        data = json.dumps(body, ensure_ascii=False).encode("utf-8")
        headers = {"Content-Type": "application/json", "Accept": "application/json"}
        if self.api_key:
            headers["Authorization"] = f"Bearer {self.api_key}"

        last_error: Optional[LLMError] = None
        for attempt in range(self.max_retries + 1):
            request = urllib.request.Request(
                self.endpoint(), data=data, headers=headers, method="POST"
            )
            raw = ""
            try:
                open_kwargs: dict[str, Any] = {"timeout": self.timeout}
                if self.endpoint().lower().startswith("https://"):
                    open_kwargs["context"] = self.ssl_context or default_ssl_context()
                with urllib.request.urlopen(request, **open_kwargs) as response:
                    raw = response.read().decode("utf-8", "replace")
            except urllib.error.HTTPError as exc:
                try:
                    detail = exc.read().decode("utf-8", "replace")[:600]
                except Exception:
                    detail = ""
                last_error = LLMError(f"LLM HTTP {exc.code}: {detail.strip()}")
                if exc.code in (408, 409, 429, 500, 502, 503, 504) and attempt < self.max_retries:
                    delay = self.retry_backoff * (2**attempt)
                    retry_after = exc.headers.get("Retry-After") if exc.headers else None
                    if retry_after:
                        try:
                            delay = max(delay, float(retry_after))
                        except ValueError:
                            pass
                    self.sleep(min(delay, 8.0))
                    continue
                raise last_error from exc
            except (urllib.error.URLError, TimeoutError, OSError) as exc:
                last_error = LLMError(f"LLM request failed: {exc}")
                if attempt < self.max_retries:
                    self.sleep(min(self.retry_backoff * (2**attempt), 8.0))
                    continue
                raise last_error from exc

            try:
                payload = json.loads(raw)
            except ValueError as exc:
                raise LLMError(f"LLM returned non-JSON response: {raw[:300]}") from exc
            if not isinstance(payload, dict):
                raise LLMError("LLM response must be a JSON object")
            if payload.get("error"):
                raise LLMError(f"LLM error: {str(payload['error'])[:500]}")
            choices = payload.get("choices")
            if not isinstance(choices, list) or not choices:
                raise LLMError(f"LLM response has no choices: {raw[:300]}")
            first = choices[0]
            if not isinstance(first, dict):
                raise LLMError("LLM choice is not an object")
            message = first.get("message")
            if not isinstance(message, dict):
                raise LLMError(f"LLM choice has no message object: {raw[:300]}")
            return message
        raise last_error or LLMError("LLM request failed")
