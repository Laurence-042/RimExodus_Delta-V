"""Export recent completed exchanges from a local Codex thread as Markdown."""

import argparse
import json
import os
import re
import sys
from dataclasses import dataclass
from pathlib import Path
from tempfile import NamedTemporaryFile


def thread_id(value):
    uuid = r"[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}"
    value = value.strip()
    match = re.fullmatch(rf"codex://threads/({uuid})/?(?:[?#].*)?", value, re.I)
    if match:
        return match[1].lower()
    if re.fullmatch(uuid, value, re.I):
        return value.lower()
    raise argparse.ArgumentTypeError("请输入 codex://threads/<UUID> 链接或 UUID。")


def positive_count(value):
    try:
        count = int(value)
    except ValueError:
        count = 0
    if count < 1:
        raise argparse.ArgumentTypeError("轮数必须是正整数。")
    return count


def read_events(path):
    with path.open("rb") as source:
        for number, line in enumerate(source, 1):
            if not line.strip():
                continue
            try:
                record = json.loads(line)
            except ValueError:
                if not line.endswith(b"\n"):  # An active rollout may still be writing.
                    break
                raise ValueError(f"{path} 第 {number} 行不是有效 JSON。") from None
            if record.get("type") != "event_msg":
                continue
            event = record["payload"]
            kind = event["type"]
            if kind == "item_completed":
                if event["item"]["type"] not in ("UserMessage", "AgentMessage"):
                    continue
            elif kind not in ("task_started", "task_complete", "turn_aborted",
                              "thread_rolled_back", "user_message", "agent_message"):
                continue
            yield record["timestamp"], event


def thread_events(root, thread):
    files = sorted(path for folder in ("sessions", "archived_sessions")
                   for path in (root / folder).rglob(f"rollout-*-{thread}.jsonl"))
    if not files:
        raise ValueError(f"在 {root} 中找不到会话 {thread}。")
    if len(files) == 1:
        for _, event in read_events(files[0]):
            yield event
        return

    # Active and archived copies can overlap. Keep file order on timestamp ties.
    unique = {}
    for path in files:
        for stamp, event in read_events(path):
            key = stamp, json.dumps(event, ensure_ascii=False, sort_keys=True)
            unique.setdefault(key, event)
    for key in sorted(unique, key=lambda key: key[0]):
        yield unique[key]


@dataclass
class Message:
    user: bool
    text: str
    phase: str
    structured: bool


def visible_message(event, seen_ids):
    kind = event["type"]
    if kind != "item_completed":
        return Message(kind == "user_message", event.get("message") or "",
                       event.get("phase"), False)

    item = event["item"]
    item_id = item.get("id")
    if item_id:
        if item_id in seen_ids:
            return None
        seen_ids.add(item_id)
    parts = []
    for part in item.get("content", []):
        if part["type"].lower() == "text":
            parts.append(part["text"])
        elif part["type"].lower() in ("image", "local_image"):
            parts.append("[图片]")
    return Message(item["type"] == "UserMessage", "\n".join(parts), item.get("phase"), True)


def completed_pairs(messages, last_answer):
    # When both formats are present, use completed items for that role.
    structured_roles = {msg.user for msg in messages if msg.structured}
    user = None
    replies = []
    final = False
    for msg in messages:
        if not msg.structured and msg.user in structured_roles:
            continue
        if msg.user:
            if user and final:
                yield user, "\n\n".join(replies)
            user, replies, final = msg.text, [], False
        elif user:
            replies.append(msg.text)
            final = msg.phase in ("final_answer", None, "")
    if user and not final and last_answer:
        if not replies or replies[-1] != last_answer:
            replies.append(last_answer)
        final = True
    if user and final:
        yield user, "\n\n".join(replies)


def recent_exchanges(events, limit):
    pairs = []
    turn_offsets = []
    messages = None
    active_id = None
    seen_ids = set()
    for event in events:
        kind = event["type"]
        if kind == "thread_rolled_back":
            count = min(event["num_turns"], len(turn_offsets))
            if count > 0:
                del pairs[turn_offsets[-count]:]
                del turn_offsets[-count:]
            messages = None
        elif kind == "task_started":
            turn_offsets.append(len(pairs))
            active_id = event.get("turn_id")
            messages = []
            seen_ids.clear()
        elif messages is not None:
            if active_id and event.get("turn_id") and event["turn_id"] != active_id:
                continue
            if kind == "turn_aborted":
                messages = None
            elif kind == "task_complete":
                pairs.extend(completed_pairs(messages, event.get("last_agent_message")))
                messages = None
            else:
                msg = visible_message(event, seen_ids)
                if msg and msg.text.strip():
                    messages.append(msg)
    return pairs[-limit:]


def markdown(thread, exchanges):
    sections = [f"# Codex 对话 · {thread}"]
    for number, (user, agent) in enumerate(exchanges, 1):
        sections.extend((f"## 第 {number} 轮", "### 用户", user, "### Agent", agent))
    if not exchanges:
        sections.append("暂无完整问答。")
    return "\n\n".join(sections) + "\n"


def write_markdown(path, content):
    if path.suffix.lower() == ".jsonl":
        raise ValueError("请选择 Markdown 输出路径，避免覆盖会话缓存。")
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = NamedTemporaryFile(dir=path.parent, delete=False)
    temporary = Path(temp.name)
    try:
        with temp:
            temp.write(content.encode("utf-8"))
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("thread", type=thread_id, help="Codex 聊天链接或 UUID")
    parser.add_argument("-n", "--turns", type=positive_count, default=6, help="最近的完整问答轮数，默认 6")
    parser.add_argument("-o", "--output", type=Path, help="UTF-8 Markdown 输出文件，默认输出到终端")
    parser.add_argument("--codex-home", type=Path, help="本地缓存目录，默认使用 CODEX_HOME 或 ~/.codex")
    args = parser.parse_args()
    root = args.codex_home or Path(os.environ.get("CODEX_HOME") or Path.home() / ".codex")
    try:
        exchanges = recent_exchanges(thread_events(root, args.thread), args.turns)
        content = markdown(args.thread, exchanges)
        if args.output:
            write_markdown(args.output, content)
        else:
            sys.stdout.reconfigure(encoding="utf-8", newline="\n")
            sys.stdout.write(content)
    except (OSError, ValueError) as exc:
        parser.exit(1, f"{parser.prog}: {exc}\n")


if __name__ == "__main__":
    main()
