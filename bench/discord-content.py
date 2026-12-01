#!/usr/bin/env python3
"""Put the words in the Savitar Media server: rules, welcome, and a first post per channel.

`bench/discord-server.py` builds the rooms; this fills them. Every seed is one
message from `SavitarBot` with the copy below, posted only where the bot has not
posted yet, so running it twice changes nothing. `#start-here` is replaced rather
than skipped, because it is the rules channel and its copy is the thing people
read first.

    uv run python bench/discord-content.py --dry
    uv run python bench/discord-content.py

It also enables the guild's Welcome screen (five channels, one line each) and
fills the guild description if it has none.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
API = "https://discord.com/api/v10"
UA = "SavitarSetup/1.0 (+https://github.com/Vyathaen)"
RED = 0xFF5C6C
GREY = 0x8A93A6

# 120 characters is the guild-description limit; truncated mid-word reads sloppy.
DESCRIPTION = (
    "Savitar Player - a Windows video player whose picture claims are measured before they "
    "ship. Releases, support and checksums."
)

# channel -> the one message the bot seeds there
SEEDS: dict[str, dict] = {
    "start-here": {
        "replace": True,
        "pin": True,
        "embeds": [
            {
                "title": "Welcome to Savitar Media",
                "color": RED,
                "description": (
                    "**Savitar Player** is a video player for Windows. It is free: no account, "
                    "no key, nothing to buy.\n\n"
                    "What makes it different is that the picture is measured, not promised. "
                    "Frame times, HDR peaks, upscaling and frame generation all carry a number "
                    "before a version ships - and the changelog prints it."
                ),
                "fields": [
                    {
                        "name": "Where everything is",
                        "value": (
                            "📣  **#announcements** - releases and maintenance\n"
                            "🧾  **#changelog** - every version, with the checksums\n"
                            "🛠️  **#support** - something is broken\n"
                            "💡  **#feature-requests** - an idea, one per post\n"
                            "🎬  **#showcase** - frames and clips worth looking at"
                        ),
                    },
                    {
                        "name": "The fastest way to get an answer",
                        "value": (
                            "The title bar has a **Report a bug** button. One click puts the "
                            "build, the three log paths and the last forty log lines on your "
                            "clipboard, then opens #support. Paste it. It needs no account, and "
                            "your film names, user name and computer name are removed before "
                            "anything is copied."
                        ),
                    },
                ],
                "footer": {"text": "Measured, not promised."},
            },
            {
                "title": "The rules",
                "color": GREY,
                "description": (
                    "1. **Be decent.** Disagree with the claim, not the person.\n"
                    "2. **One problem, one thread.** #support is for one bug with one log, not "
                    "a diary of the evening.\n"
                    "3. **No piracy.** No keys, no cracks, no links or names of films you did "
                    "not pay for.\n"
                    "4. **No advertising and no unsolicited DMs.** Self-promotion asks first.\n"
                    "5. **Numbers over adjectives.** \"It stutters\" is a feeling; \"35 % dropped "
                    "frames at 4K on 0.60.26\" is a report.\n"
                    "6. **Do not paste personal paths or names.** The player strips them; do "
                    "not type them back in."
                ),
                "footer": {"text": "A warning, then a mute, then a ban."},
            },
        ],
    },
    "announcements": {
        "pin": True,
        "embeds": [
            {
                "title": "The server is open",
                "color": RED,
                "description": (
                    "Releases and maintenance notices land here. Every version also lands in "
                    "#changelog with its headline changes and the sha256 of the setup and the "
                    "zip, so a download can be checked against the notes it claims to be.\n\n"
                    "Nothing is posted here that is not shipped."
                ),
                "fields": [
                    {
                        "name": "Want a ping when a version ships?",
                        "value": "Take **Release pings** in *Channels & Roles* - it is one tick, no questions.",
                    }
                ],
            }
        ],
    },
    "support": {
        "replace": True,
        "pin": True,
        "embeds": [
            {
                "title": "Before you post",
                "color": RED,
                "description": (
                    "A report gets fixed when it can be reproduced. Three things do that: the "
                    "version, what you played, and what happened instead."
                ),
                "fields": [
                    {
                        "name": "The fast route",
                        "value": (
                            "Title bar → **Report a bug**. It copies the build, the three paths "
                            "and the last forty log lines, then opens this channel."
                        ),
                    },
                    {
                        "name": "A post that gets fixed names",
                        "value": (
                            "• the version, from the title bar\n"
                            "• the film: resolution, HDR or SDR, codec\n"
                            "• what you expected, and what the player did instead\n"
                            "• whether it happens on every film or one"
                        ),
                    },
                    {
                        "name": "What not to paste",
                        "value": (
                            "Your own file names, folders or user name. The log is already "
                            "stripped of them - pasting the originals back in undoes that."
                        ),
                    },
                ],
            }
        ],
    },
    "setup-and-quality": {
        "embeds": [
            {
                "title": "The picture",
                "color": RED,
                "description": (
                    "HDR mapping, upscaling, debanding, frame generation and render resolution "
                    "are discussed here. They are also the settings people notice last and argue "
                    "about most, so bring the frame and the settings together."
                ),
                "fields": [
                    {
                        "name": "Worth knowing",
                        "value": (
                            "Everything that changes the picture sits in the **PLAYBACK** card, "
                            "and #changelog says what moved and what it measured."
                        ),
                    },
                    {
                        "name": "Before you ask",
                        "value": "Search #known-issues and #support first; the answer is often already a number.",
                    },
                ],
            }
        ],
    },
    # `#feature-requests` and `#bug-reports` have no seed: both are forums, which
    # take no channel message - Discord refuses one. Their copy is the channel's
    # guidelines (`topic` in bench/discord-server.py), read above the title box at
    # the moment somebody posts (2026-11-30).
    "showcase": {
        "embeds": [
            {
                "title": "Show, don't tell",
                "color": RED,
                "description": (
                    "Screenshots, clips and before/after frames. A picture with no settings is a "
                    "picture nobody can reproduce, so say which version, which settings and what "
                    "the source was."
                ),
                "fields": [
                    {
                        "name": "Include",
                        "value": "version · resolution · HDR or SDR · the settings that mattered · what changed between the two frames",
                    }
                ],
            }
        ],
    },
    "introductions": {
        "embeds": [
            {
                "title": "Say hello",
                "color": GREY,
                "description": (
                    "Three lines is enough:\n\n"
                    "• what you watch\n"
                    "• what your machine is\n"
                    "• what you want the player to do better\n\n"
                    "Nobody is expected to write an essay, and nobody is judged on the GPU."
                ),
            }
        ],
    },
    "general": {
        "replace": True,
        "embeds": [
            {
                "title": "This is #general",
                "color": GREY,
                "description": (
                    "Anything that is not a support ticket: films, hardware, the last thing you "
                    "watched. Support goes in #support so it can be found later; the two are not "
                    "interchangeable."
                ),
            }
        ],
    },
    "dev-log": {
        "embeds": [
            {
                "title": "What gets written here",
                "color": RED,
                "description": (
                    "Measurements, including the ones that ended in *nothing changed*. If a "
                    "number is not measured, it is not published: frame times, dropped frames, "
                    "HDR peaks, and what was rejected and why."
                ),
                "fields": [
                    {
                        "name": "Not here",
                        "value": "Release notes - those are #changelog. Questions - those are #support.",
                    }
                ],
            }
        ],
    },
    "known-issues": {
        "pin": True,
        "embeds": [
            {
                "title": "Nothing confirmed yet",
                "color": GREY,
                "description": (
                    "A confirmed defect lands here with what triggers it and the version that "
                    "fixes it. If it is not listed, it is not confirmed - post it in #support "
                    "with a log and it either reproduces or it does not."
                ),
            }
        ],
    },
}

WELCOME_SCREEN = {
    "description": (
        "A video player for Windows with its picture measured, not promised. Free, no account."
    ),
    "channels": [
        ("start-here", "Rules, and where everything is", "👋"),
        ("announcements", "What shipped", "📣"),
        ("changelog", "Every version, with checksums", "🧾"),
        ("support", "Something broken? Start here", "🛠️"),
        ("feature-requests", "One idea per post", "💡"),
    ],
}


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


class Api:
    def __init__(self, token: str) -> None:
        self.token = token
        self.calls = 0

    def __call__(self, method: str, path: str, payload: dict | None = None, reason: str | None = None):
        body = None if payload is None else json.dumps(payload).encode()
        for attempt in range(5):
            request = urllib.request.Request(API + path, data=body, method=method)
            request.add_header("Authorization", "Bot " + self.token)
            request.add_header("User-Agent", UA)
            if body is not None:
                request.add_header("Content-Type", "application/json")
            if reason:
                request.add_header("X-Audit-Log-Reason", reason)
            try:
                self.calls += 1
                with urllib.request.urlopen(request, timeout=30) as handle:
                    raw = handle.read()
                    return json.loads(raw) if raw else None
            except urllib.error.HTTPError as error:
                text = error.read().decode("utf-8", "replace")
                if error.code == 429 and attempt < 4:
                    try:
                        wait = float(json.loads(text).get("retry_after", 1.0))
                    except Exception:
                        wait = 1.0
                    time.sleep(wait + 0.2)
                    continue
                raise SystemExit(f"{method} {path} -> {error.code}: {text[:400]}")
        raise SystemExit(f"{method} {path} -> rate limited")


def message(embeds: list[dict]) -> dict:
    return {"embeds": embeds, "allowed_mentions": {"parse": []}}


def signature(embeds: list[dict]) -> list[tuple]:
    """What the copy says, ignoring the fields Discord adds on the way back."""
    return [
        (
            e.get("title"),
            e.get("description"),
            tuple((f.get("name"), f.get("value")) for f in e.get("fields") or []),
            (e.get("footer") or {}).get("text"),
        )
        for e in embeds
    ]


def seed(api: Api, bot_id: str, name: str, channel: str, spec: dict, dry: bool) -> None:
    existing = api("GET", f"/channels/{channel}/messages?limit=50")
    mine = [m for m in existing if (m.get("author") or {}).get("id") == bot_id]
    wanted = signature(spec["embeds"])
    if any(signature(m.get("embeds") or []) == wanted for m in mine):
        print(f"  #{name}: already seeded")
        return
    if spec.get("replace") and mine:
        if dry:
            print(f"  #{name}: would replace {len(mine)} bot message(s)")
            return
        for m in mine:
            api("DELETE", f"/channels/{channel}/messages/{m['id']}", reason="Savitar content seed")
        mine = []
    if mine:
        print(f"  #{name}: already seeded")
        return
    if dry:
        print(f"  #{name}: would post {spec['embeds'][0]['title']!r}")
        return
    posted = api("POST", f"/channels/{channel}/messages", message(spec["embeds"]), "Savitar content seed")
    detail = f"#{name}: posted {spec['embeds'][0]['title']!r}"
    if spec.get("pin"):
        api("PUT", f"/channels/{channel}/pins/{posted['id']}")
        detail += " and pinned"
        for m in api("GET", f"/channels/{channel}/messages?limit=10"):
            if m.get("type") == 6:  # the "pinned a message" notice
                api("DELETE", f"/channels/{channel}/messages/{m['id']}")
    print("  " + detail)


def welcome_screen(api: Api, guild: str, channels: dict, dry: bool) -> None:
    payload = {
        "enabled": True,
        "description": WELCOME_SCREEN["description"][:140],
        "welcome_channels": [
            {"channel_id": channels[name], "description": text[:42], "emoji_name": emoji}
            for name, text, emoji in WELCOME_SCREEN["channels"]
            if name in channels
        ],
    }
    if dry:
        print(f"  welcome screen: would enable with {len(payload['welcome_channels'])} channels")
        return
    api("PATCH", f"/guilds/{guild}/welcome-screen", payload, "Savitar content seed")
    print(f"  welcome screen: enabled with {len(payload['welcome_channels'])} channels")


def guild_description(api: Api, guild: str, current: str, dry: bool) -> None:
    if current:
        print("  guild description: already set")
        return
    if dry:
        print("  guild description: would be set")
        return
    api("PATCH", f"/guilds/{guild}", {"description": DESCRIPTION[:120]}, "Savitar content seed")
    print("  guild description: set")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dry", action="store_true")
    args = parser.parse_args()

    load_env()
    token = os.environ.get("DISCORD_TOKEN", "").strip()
    guild = os.environ.get("DISCORD_GUILD_ID", "").strip()
    ids = ROOT / ".discord" / "guild.json"
    if not token or not guild or not ids.exists():
        print("need DISCORD_TOKEN, DISCORD_GUILD_ID and .discord/guild.json (run bench/discord-server.py)", file=sys.stderr)
        return 2
    channels = json.loads(ids.read_text(encoding="utf-8"))["channels"]
    api = Api(token)
    bot_id = api("GET", "/users/@me")["id"]
    info = api("GET", f"/guilds/{guild}")
    forums = {c["name"] for c in api("GET", f"/guilds/{guild}/channels") if c["type"] == 15}

    print(f"{'dry run - ' if args.dry else ''}seeding {len(SEEDS)} channels")
    for name, spec in SEEDS.items():
        if name not in channels:
            print(f"  #{name}: missing, skipped")
            continue
        if name in forums:
            print(f"  #{name}: forum - its guidelines carry the copy, nothing to post")
            continue
        seed(api, bot_id, name, channels[name], spec, args.dry)
    welcome_screen(api, guild, channels, args.dry)
    guild_description(api, guild, info.get("description") or "", args.dry)
    print(f"{api.calls} API calls")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
