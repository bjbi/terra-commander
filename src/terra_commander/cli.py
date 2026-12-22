"""Command line entry point for terra-commander."""

from __future__ import annotations

import argparse
import json
import os
import sys
import time
from pathlib import Path
from typing import Optional

from . import __version__
from .agent import CommanderAgent
from .body import BodyConfig, BodyError, ProtocolBody, default_body_dll, default_dotnet
from .llm import ChatCompletionsClient, LLMError
from .tools import CommanderTools


def _load_env_file(path: Path) -> None:
    if not path.is_file():
        raise FileNotFoundError(f"env file not found: {path}")
    for raw in path.read_text(encoding="utf-8-sig").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        key = key.strip()
        value = value.strip().strip('"').strip("'")
        if key and key not in os.environ:
            os.environ[key] = value


def _resolve_api_key(explicit_env: Optional[str]) -> str:
    if explicit_env:
        value = os.environ.get(explicit_env, "")
        if value:
            return value
    for name in ("TERRA_LLM_API_KEY", "OPENAI_API_KEY", "DEEPSEEK_API_KEY"):
        value = os.environ.get(name, "")
        if value:
            return value
    return ""


def _short(text: str, limit: int = 280) -> str:
    text = text.replace("\r", " ").replace("\n", " ")
    return text if len(text) <= limit else text[:limit] + "…"


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="terra-commander",
        description="LLM commander + headless Terraria protocol bot body.",
    )
    parser.add_argument("--version", action="version", version=f"%(prog)s {__version__}")
    sub = parser.add_subparsers(dest="command", required=True)
    run = sub.add_parser("run", help="run one natural-language goal through the LLM commander")
    run.add_argument("goal", help="what the bot should accomplish, in natural language")
    run.add_argument("--host", default="127.0.0.1", help="Terraria server host (default: 127.0.0.1)")
    run.add_argument("--port", type=int, default=7777, help="Terraria server port (default: 7777)")
    run.add_argument("--name", default="Atlas", help="in-game bot name (default: Atlas)")
    run.add_argument(
        "--body-lifetime",
        type=int,
        default=21600,
        help="maximum body process lifetime in seconds (default: 21600)",
    )
    run.add_argument(
        "--dotnet",
        default=default_dotnet(),
        help="dotnet executable (or set TERRA_DOTNET)",
    )
    run.add_argument(
        "--body-dll",
        default=str(default_body_dll()),
        help="compiled protocol body assembly (or set TERRA_BODY_DLL)",
    )
    run.add_argument("--base-url", default=os.environ.get("TERRA_LLM_BASE_URL"), help="OpenAI-compatible base URL")
    run.add_argument("--model", default=os.environ.get("TERRA_LLM_MODEL"), help="model name")
    run.add_argument(
        "--api-key-env",
        default=None,
        help="name of the environment variable holding the API key "
        "(default lookup: TERRA_LLM_API_KEY, OPENAI_API_KEY, DEEPSEEK_API_KEY)",
    )
    run.add_argument("--temperature", type=float, default=0.2)
    run.add_argument("--timeout", type=float, default=120.0, help="LLM request timeout in seconds")
    run.add_argument("--max-steps", type=int, default=12, help="maximum LLM turns (default: 12)")
    run.add_argument("--allow-teleport", action="store_true", help="expose the cheat-like goto teleport tool")
    run.add_argument("--env-file", default=None, help="optional KEY=VALUE file such as .env")
    run.add_argument("--transcript", default=None, help="optional path to write the full LLM/tool transcript JSON")
    run.add_argument("--verbose-body", action="store_true", help="stream raw protocol body log lines to stderr")
    return parser


def main(argv: Optional[list[str]] = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")  # type: ignore[attr-defined]
        except Exception:
            pass
    args = build_parser().parse_args(argv)
    if args.command != "run":
        return 2

    if args.env_file:
        try:
            _load_env_file(Path(args.env_file))
        except OSError as exc:
            print(f"[terra-commander] {exc}", file=sys.stderr)
            return 2
        if not args.base_url:
            args.base_url = os.environ.get("TERRA_LLM_BASE_URL")
        if not args.model:
            args.model = os.environ.get("TERRA_LLM_MODEL")

    if not args.base_url:
        print("[terra-commander] missing --base-url or TERRA_LLM_BASE_URL", file=sys.stderr)
        return 2
    if not args.model:
        print("[terra-commander] missing --model or TERRA_LLM_MODEL", file=sys.stderr)
        return 2
    api_key = _resolve_api_key(args.api_key_env)

    client = ChatCompletionsClient(
        base_url=args.base_url,
        model=args.model,
        api_key=api_key,
        timeout=args.timeout,
        temperature=args.temperature,
    )

    body_callback = (lambda line: print(f"[body] {line}", file=sys.stderr)) if args.verbose_body else None
    config = BodyConfig(
        host=args.host,
        port=args.port,
        name=args.name,
        lifetime_s=args.body_lifetime,
        dotnet=args.dotnet,
        body_dll=Path(args.body_dll),
    )
    body = ProtocolBody(config, on_line=body_callback)

    def on_event(kind: str, data: dict) -> None:
        if kind == "assistant":
            if data.get("content"):
                print(f"[commander] {_short(data['content'])}")
        elif kind == "tool_call":
            print(f"[commander] -> {data['name']} {_short(str(data.get('arguments') or ''), 200)}")
        elif kind == "tool_result":
            print(f"[body] <- {data['name']}: {_short(str(data.get('content') or ''), 320)}")

    print(f"[terra-commander] starting protocol body '{args.name}' -> {args.host}:{args.port} …")
    try:
        body.start()
    except BodyError as exc:
        print(f"[terra-commander] body startup failed: {exc}", file=sys.stderr)
        return 2

    exit_code = 0
    try:
        tools = CommanderTools(body, allow_teleport=args.allow_teleport)
        agent = CommanderAgent(client, tools, max_steps=args.max_steps, on_event=on_event)
        result = agent.run(args.goal)
        print("\n=== final ===")
        print(result.final_message)
        if args.transcript:
            transcript_path = Path(args.transcript)
            if transcript_path.parent and str(transcript_path.parent) != "":
                transcript_path.parent.mkdir(parents=True, exist_ok=True)
            transcript_path.write_text(
                json.dumps(
                    {
                        "goal": args.goal,
                        "final_message": result.final_message,
                        "steps": result.steps,
                        "stopped_reason": result.stopped_reason,
                        "server": {"host": args.host, "port": args.port, "bot": args.name},
                        "model": args.model,
                        "messages": result.transcript,
                        "finished_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )
        if result.stopped_reason != "final_answer":
            exit_code = 3
    except LLMError as exc:
        print(f"[terra-commander] LLM error: {exc}", file=sys.stderr)
        exit_code = 1
    except KeyboardInterrupt:
        print("\n[terra-commander] interrupted", file=sys.stderr)
        exit_code = 130
    except Exception as exc:  # pragma: no cover - defensive CLI boundary
        print(f"[terra-commander] error: {type(exc).__name__}: {exc}", file=sys.stderr)
        exit_code = 1
    finally:
        try:
            body.close()
        except Exception:
            pass
        print("[terra-commander] protocol body stopped")
    return exit_code
