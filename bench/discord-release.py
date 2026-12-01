#!/usr/bin/env python3
"""Post a **public** release to `#changelog` as `SavitarBot`.

Only `docs/changelog/<version>.md` is posted - one note per build that actually went
out as a beta. `docs/history/` is the private engineering log: a dev build that was
never published is never announced here, and nothing about it reaches the server.

The note becomes one message: `Savitar Player <version> · <stage>`, its opening
paragraph, the bullets under "What changed", the file names and their sha256 from
`SHA256SUMS.txt`.

    uv run python bench/discord-release.py docs/changelog/0.60.83.md --dry
    uv run python bench/discord-release.py docs/changelog/0.60.83.md
    uv run python bench/discord-release.py docs/changelog/0.60.85.md --edit

`--edit` rewrites the version's existing post in place (its title is the version,
so it can be found) instead of posting a second one - a note corrected after the
owner read it must not appear twice in the channel.

The token is `DISCORD_TOKEN` in `.env`, the channel id comes from
`.discord/guild.json` (written by `bench/discord-server.py`) or `--channel`. It
posts as the bot rather than through a webhook on purpose: a webhook's embeds are
silently stripped in a channel where `@everyone` cannot send, and `#changelog` is
read-only by design.
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import re
import sys
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
API = "https://discord.com/api/v10"
COLOUR = 0xFF5C6C


def load_env() -> None:
    env = ROOT / ".env"
    if not env.exists():
        return
    for line in env.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        os.environ.setdefault(key.strip(), value.strip().strip('"').strip("'"))


def plain(text: str) -> str:
    text = text.replace("**", "").replace("`", "")
    text = re.sub(r"\[([^\]]+)\]\([^)]+\)", r"\1", text)
    return re.sub(r"\s+", " ", text).strip()


def sections(markdown: str) -> tuple[str, dict[str, list[str]]]:
    """The opening paragraph and each `## heading` as its own block of lines."""
    body = markdown.split("\n", 1)[1] if markdown.startswith("# ") else markdown
    opening, blocks, current, closed = [], {}, None, False
    for line in body.splitlines():
        if line.startswith("## "):
            current = line[3:].strip().lower()
            blocks[current] = []
            continue
        if current:
            blocks[current].append(line)
        elif not closed:
            # Only the opening paragraph: the rest of the entry belongs to the
            # "What changed" bullets, not to a wall of text under the title.
            if line.strip():
                opening.append(line)
            elif opening:
                closed = True
    return plain("\n".join(opening)), blocks


def bullets(blocks: dict[str, list[str]], heading: str) -> list[str]:
    out = []
    for name, lines in blocks.items():
        if name != heading:
            continue
        for line in lines:
            stripped = line.strip()
            if stripped.startswith("- "):
                out.append(plain(stripped[2:]))
            elif stripped and out:
                out[-1] = plain(out[-1] + " " + stripped)
    return out


def hashes(version: str) -> list[str]:
    path = ROOT / "SHA256SUMS.txt"
    if not path.exists():
        return []
    found = []
    for line in path.read_text(encoding="utf-8").splitlines():
        parts = line.split()
        if len(parts) >= 2 and version in parts[-1]:
            found.append(f"{parts[0].lower()}  {Path(parts[-1]).name}")
    return found


def build(entry: Path) -> dict:
    markdown = entry.read_text(encoding="utf-8-sig")
    version = entry.stem
    stage = "BETA"
    for line in markdown.splitlines():
        match = re.match(r"^Stage:\s*([A-Za-z]+)", line.strip())
        if match:
            stage = match.group(1).upper()
    # The metadata belongs to the note, not to the message.
    markdown = "\n".join(
        "" if re.match(r"^(Date|Stage):", line.strip()) else line
        for line in markdown.splitlines()
    )
    opening, blocks = sections(markdown)
    changed = bullets(blocks, "what changed")
    sums = hashes(version)
    files = [line.split("  ", 1)[1] for line in sums]

    fields = []
    if changed:
        fields.append({"name": "What changed", "value": "\n".join(f"- {b}" for b in changed)[:1024]})
    if files:
        fields.append({"name": "Files", "value": "\n".join(files)[:1024]})
    if sums:
        fields.append({"name": "SHA-256", "value": "```\n" + "\n".join(sums)[:1000] + "\n```"})
    if not fields:
        fields.append({"name": "Detail", "value": "The entry is in `docs/history/`."})

    return {
        "embeds": [
            {
                "title": f"Savitar Player {version} · {stage}",
                "description": opening[:2000] or f"Version {version} is out.",
                "color": COLOUR,
                "fields": fields,
                "footer": {"text": f"Savitar Player {version} · {stage}"},
                "timestamp": dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds"),
            }
        ]
    }


def channel_id(override: str | None) -> str:
    if override:
        return override
    path = ROOT / ".discord" / "guild.json"
    if not path.exists():
        return ""
    return (json.loads(path.read_text(encoding="utf-8")).get("channels") or {}).get("changelog", "")


def existing_post(token: str, channel: str, title: str) -> str | None:
    """The id of a recent message already carrying this version's title.

    A release is posted once. The check reads the last 100 messages of the
    channel - far more than a version's worth of releases - and matches the
    embed title exactly, because that title is built from the version alone.
    """
    request = urllib.request.Request(
        f"{API}/channels/{channel}/messages?limit=100",
        headers={"Authorization": "Bot " + token, "User-Agent": "SavitarRelease/1.0"},
    )
    try:
        with urllib.request.urlopen(request, timeout=30) as handle:
            messages = json.load(handle)
    except urllib.error.HTTPError as error:
        print(f"cannot read #{channel}: {error.code} {error.read().decode('utf-8', 'replace')[:300]}", file=sys.stderr)
        raise SystemExit(1)
    for message in messages:
        for embed in message.get("embeds") or []:
            if (embed.get("title") or "") == title:
                return message["id"]
    return None


def post(token: str, channel: str, payload: dict) -> dict:
    request = urllib.request.Request(
        f"{API}/channels/{channel}/messages",
        data=json.dumps(payload).encode(),
        method="POST",
        headers={"Authorization": "Bot " + token, "Content-Type": "application/json", "User-Agent": "SavitarRelease/1.0"},
    )
    try:
        with urllib.request.urlopen(request, timeout=30) as handle:
            return json.load(handle)
    except urllib.error.HTTPError as error:
        print(f"post refused: {error.code} {error.read().decode('utf-8', 'replace')[:400]}", file=sys.stderr)
        raise SystemExit(1)


def edit(token: str, channel: str, message: str, payload: dict) -> dict:
    request = urllib.request.Request(
        f"{API}/channels/{channel}/messages/{message}",
        data=json.dumps({"embeds": payload["embeds"]}).encode(),
        method="PATCH",
        headers={"Authorization": "Bot " + token, "Content-Type": "application/json", "User-Agent": "SavitarRelease/1.0"},
    )
    try:
        with urllib.request.urlopen(request, timeout=30) as handle:
            return json.load(handle)
    except urllib.error.HTTPError as error:
        print(f"edit refused: {error.code} {error.read().decode('utf-8', 'replace')[:400]}", file=sys.stderr)
        raise SystemExit(1)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("entries", nargs="+", help="docs/changelog/<version>.md (public notes only)")
    parser.add_argument("--dry", action="store_true", help="print the payload, post nothing")
    parser.add_argument("--channel", help="channel id, if not .discord/guild.json")
    parser.add_argument("--edit", action="store_true",
                        help="rewrite this version's existing post in place instead of leaving it or posting again")
    args = parser.parse_args()

    load_env()
    token = os.environ.get("DISCORD_TOKEN", "").strip()
    channel = channel_id(args.channel)
    if not args.dry and (not token or not channel):
        print("need DISCORD_TOKEN in .env and a channel id (run bench/discord-server.py)", file=sys.stderr)
        return 2

    for name in args.entries:
        entry = Path(name)
        if not entry.is_absolute():
            entry = ROOT / entry
        payload = build(entry)
        title = payload["embeds"][0]["title"]
        if args.dry:
            print(f"--- {title} ---")
            print(json.dumps(payload, indent=2, ensure_ascii=False))
            continue
        already = existing_post(token, channel, title)
        if already and not args.edit:
            print(f"already there: {title} (message {already}) - nothing posted")
            continue
        if already:
            message = edit(token, channel, already, payload)
            print(f"edited {already} in #{channel}: {title} ({len(message.get('embeds') or [])} embed)")
            continue
        message = post(token, channel, payload)
        print(f"posted {message.get('id')} in #{channel}: {title} ({len(message.get('embeds') or [])} embed)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
