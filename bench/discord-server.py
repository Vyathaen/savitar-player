#!/usr/bin/env python3
"""Build the Savitar Media Discord server from `SavitarBot`.


The bot is the owner's own application, so nothing here needs an OAuth
integration or anyone's personal account: the token comes from `.env`
(`DISCORD_TOKEN`) and never appears in output.

Every step is idempotent - a category, channel, role or webhook is looked up by
name and only created when it is missing, and an existing channel is moved into
its category rather than replaced. Nothing is ever deleted, except the stale
`Savitar reports` webhook on `#bug-reports-archive`: `#bug-reports` was a text
room before it became a forum, and a webhook cannot move with it. The ping is
created on the forum when it is missing, the leftover in ARCHIVE is removed, and
its URL is written to `reporting/.report-webhook.txt`, so the file the Worker is
configured from and the room it posts into cannot drift apart.

One step rearranges rather than adds: a channel spec with `forum: True` is a
forum (`type: 15`), and Discord will not convert a text channel into one, so a
text room holding that name is moved into ARCHIVE as `<name>-archive` (read-only,
its history intact) and the forum is created fresh under the plain name. That is
the only time this script moves anything on purpose, and a rerun finds the forum
and adds only the tags it lacks.

    uv run python bench/discord-server.py --dry          # print the plan
    uv run python bench/discord-server.py                # apply
    uv run python bench/discord-server.py --community    # + community + onboarding

`--community` turns the guild into a Community server (rules channel
`#start-here`, updates channel `#announcements`) and writes the Channels &
Roles onboarding prompts that hand out the opt-in roles.

Writes `.discord/guild.json` (ids for `bench/discord-release.py`), gitignored.
`bench/discord-release.py` posts a release to `#changelog` as this bot: a webhook
would have its embeds stripped there, because `@everyone` may not send.
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import struct
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
API = "https://discord.com/api/v10"
UA = "SavitarSetup/1.0 (+https://github.com/Vyathaen)"

# --- permissions -----------------------------------------------------------

BITS = {
    "VIEW_CHANNEL": 1 << 10,
    "SEND_MESSAGES": 1 << 11,
    "SEND_TTS": 1 << 12,
    "MANAGE_MESSAGES": 1 << 13,
    "EMBED_LINKS": 1 << 14,
    "ATTACH_FILES": 1 << 15,
    "READ_MESSAGE_HISTORY": 1 << 16,
    "MENTION_EVERYONE": 1 << 17,
    "USE_EXTERNAL_EMOJIS": 1 << 18,
    "ADD_REACTIONS": 1 << 6,
    "MANAGE_THREADS": 1 << 34,
    "CREATE_PUBLIC_THREADS": 1 << 35,
    "CREATE_PRIVATE_THREADS": 1 << 36,
    "SEND_MESSAGES_IN_THREADS": 1 << 38,
    "CONNECT": 1 << 20,
    "SPEAK": 1 << 21,
    "STREAM": 1 << 9,
    "USE_VAD": 1 << 25,
    "VIEW_AUDIT_LOG": 1 << 7,
}


def perm(*names: str) -> int:
    total = 0
    for name in names:
        total |= BITS[name]
    return total


# EMBED_LINKS and ATTACH_FILES sit in the read-only allow set because a webhook
# executes under the channel's permissions: without them Discord posts the
# message and silently drops its embeds, which is how the first changelog post
# arrived empty.
READ = ("VIEW_CHANNEL", "READ_MESSAGE_HISTORY", "ADD_REACTIONS", "EMBED_LINKS", "ATTACH_FILES")
SEND = (
    "VIEW_CHANNEL",
    "SEND_MESSAGES",
    "READ_MESSAGE_HISTORY",
    "ADD_REACTIONS",
    "EMBED_LINKS",
    "ATTACH_FILES",
    "CREATE_PUBLIC_THREADS",
    "CREATE_PRIVATE_THREADS",
    "SEND_MESSAGES_IN_THREADS",
)
QUIET = (
    "SEND_MESSAGES",
    "SEND_TTS",
    "MENTION_EVERYONE",
    "CREATE_PUBLIC_THREADS",
    "CREATE_PRIVATE_THREADS",
    "SEND_MESSAGES_IN_THREADS",
)
SPEAKER = SEND + ("MANAGE_MESSAGES",)

# --- the shape of the server ----------------------------------------------

ROLES = [
    # name, colour, hoisted, mentionable, guild permissions
    ("Maintainer", 0xFF5C6C, True, True, ("MANAGE_MESSAGES", "MANAGE_THREADS", "VIEW_AUDIT_LOG")),
    ("Tester", 0xF5A524, True, True, ("MANAGE_MESSAGES",)),
    ("Contributor", 0x4CC38A, True, False, ()),
    ("Supporter", 0xEB459E, True, False, ()),
    ("Release pings", 0x5865F2, False, True, ()),
    ("Support pings", 0x14B8A6, False, True, ()),
    ("Performance", 0x38BDF8, False, False, ()),
    ("HDR", 0xA78BFA, False, False, ()),
    ("Frame generation", 0x34D399, False, False, ()),
]

STRUCTURE = [
    {
        "name": "START HERE",
        "read_only": True,
        "channels": [
            {
                "name": "start-here",
                "topic": "What Savitar Player is, where the download is, and how to get an answer fast.",
            },
            {
                "name": "announcements",
                "topic": "Releases, maintenance and anything that changes how the player behaves.",
                "speakers": ["Maintainer"],
            },
            {
                "name": "changelog",
                "topic": "Every version with its headline changes and the checksums of the files you downloaded.",
                "speakers": ["Maintainer"],
            },
        ],
    },
    {
        "name": "COMMUNITY",
        "channels": [
            {"name": "general", "topic": "Anything that is not a support ticket. Be decent to each other."},
            {
                "name": "introductions",
                "topic": "One post: what you watch, what your machine is, what you want the player to do.",
            },
            {
                "name": "showcase",
                "topic": "Screenshots, clips and before/after frames. Say which version and which settings.",
            },
            {"name": "off-topic", "topic": "Films, hardware, whatever. Keep it out of the support channels."},
        ],
    },
    {
        "name": "PLAYER",
        "channels": [
            {
                "name": "support",
                "topic": "Version, what you played, what happened instead. The report button in the title bar fills this in for you.",
            },
            {
                "name": "setup-and-quality",
                "topic": "HDR, tone mapping, upscaling, frame generation and the settings that reach them.",
            },
            {
                # A forum, not a text room: one idea per post, and the tags carry the
                # answer so the list reads as a state rather than a conversation
                # (2026-11-30). `topic` is a forum's guidelines - the words Discord
                # shows above the title box - so the card that used to be pinned in
                # the channel now lives here, where it is read at the moment of posting.
                "name": "feature-requests",
                "forum": True,
                "tags": ["Under review", "Planned", "Shipped", "Declined"],
                "topic": (
                    "One idea per post, and the problem before the solution. \"Add a slider\" is a "
                    "solution; \"dark scenes crush on my OLED\" is a problem somebody can measure. "
                    "Say what you were doing, what the player made you do instead, what you already "
                    "tried and what would count as fixed. Declined requests are answered with why, "
                    "not silence."
                ),
            },
            {
                # Reports published from the inbox land here as their own thread, so
                # the channel is a record rather than a chat: one report, one post, with
                # the log attached and the reporter's name nowhere (2026-11-30).
                "name": "bug-reports",
                "forum": True,
                "tags": ["New", "Confirmed", "Needs info", "Fixed"],
                "topic": (
                    "Published reports. A report from the player's own button is triaged first and "
                    "then published here as its own post, with the log attached and the reporter's "
                    "name nowhere. Reply in the post, not in #support.\n\n"
                    "Before filing anything yourself, search the public tracker: "
                    "https://github.com/Vyathaen/savitar-player-reports"
                ),
            },
        ],
    },
    {
        "name": "DEV",
        "channels": [
            {
                "name": "dev-log",
                "read_only": True,
                "speakers": ["Maintainer"],
                "topic": "What is being measured, what was rejected and why. Numbers, not promises.",
            },
            {
                "name": "known-issues",
                "read_only": True,
                "speakers": ["Maintainer", "Tester"],
                "topic": "Confirmed defects, what triggers them, and the version that fixes them.",
            },
            {
                "name": "mod-log",
                "private": True,
                "topic": "AutoMod catches, deletions and joins. Staff only - nobody else can see this channel.",
            },
        ],
    },
    {
        "name": "VOICE",
        "channels": [
            {"name": "Lounge", "type": 2},
            {"name": "Watch Party", "type": 2},
            {"name": "Support Room", "type": 2},
        ],
    },
]

WELCOME = (
    "**Savitar Player** - a Windows video player on mpv and VapourSynth, with every "
    "picture claim measured before a version ships.\n\n"
    "**Start here**\n"
    "- **Download** - the latest build is pinned in <#announcements>\n"
    "- **Every version** - headline changes and checksums in <#changelog>\n"
    "- **Something looks wrong** - <#support>, and the report button in the title bar "
    "fills the post in for you\n"
    "- **An idea** - <#feature-requests>, one per post\n\n"
    "Pick **Release pings** in *Channels & Roles* if you want to hear about versions."
)

ONBOARDING_PROMPTS = [
    {
        "title": "What brings you here?",
        "single_select": False,
        "required": True,
        "in_onboarding": True,
        "type": 0,
        "options": [
            {"title": "Watch and talk", "description": "General chat and off-topic", "channel_ids": ["general", "off-topic"]},
            {"title": "Get help with a film", "description": "Support and setup questions", "channel_ids": ["support", "setup-and-quality"]},
            {"title": "Follow development", "description": "Changelog, dev log and known issues", "channel_ids": ["changelog", "dev-log", "known-issues"]},
        ],
    },
    {
        "title": "Ping me when...",
        "single_select": False,
        "required": False,
        "in_onboarding": True,
        "type": 0,
        "options": [
            {"title": "A version ships", "role_ids": ["Release pings"]},
            {"title": "Someone needs a hand", "role_ids": ["Support pings"]},
        ],
    },
    {
        "title": "What do you care about?",
        "single_select": False,
        "required": False,
        "in_onboarding": True,
        "type": 0,
        "options": [
            {"title": "Performance", "description": "Frame times, drops, GPU headroom", "role_ids": ["Performance"]},
            {"title": "HDR", "description": "Tone mapping, peaks, black floors", "role_ids": ["HDR"]},
            {"title": "Frame generation", "description": "RIFE and the compute packs", "role_ids": ["Frame generation"]},
        ],
    },
    # The question Discord would not take on the screening form. It is a sample,
    # not a gate: every option grants #general, which is a default channel anyway,
    # because the API refuses an option with no role and no channel
    # (ROLE_OR_CHANNEL_REQUIRED) - so picking anything, or skipping it, changes
    # what a member sees not at all.
    {
        "title": "How did you find the player?",
        "single_select": True,
        "required": False,
        "in_onboarding": True,
        "type": 0,
        "options": [
            {"title": "A search engine", "description": "Google, Bing or another search", "channel_ids": ["general"]},
            {"title": "A video", "description": "YouTube or a clip someone shared", "channel_ids": ["general"]},
            {"title": "A friend", "description": "Someone told me about it", "channel_ids": ["general"]},
            {"title": "The website", "description": "I found the site first", "channel_ids": ["general"]},
            {"title": "Other", "description": "Somewhere else", "channel_ids": ["general"]},
        ],
    },
]

# The report ping's webhook belongs to the forum, and `reporting/.report-webhook.txt`
# is the copy the Worker is configured from. Both are owned here, because the room
# moved once and a URL left behind posted into a channel nobody reads (2026-11-30).
REPORT_CHANNEL = "bug-reports"
REPORT_ARCHIVE = "bug-reports-archive"
REPORT_WEBHOOK = "Savitar reports"
REPORT_WEBHOOK_FILE = ROOT / "reporting" / ".report-webhook.txt"

DEFAULT_CHANNELS = [
    "general",
    "introductions",
    "showcase",
    "off-topic",
    "support",
    "setup-and-quality",
    "feature-requests",
]

# --- plumbing --------------------------------------------------------------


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


class Discord:
    def __init__(self, token: str) -> None:
        self.token = token
        self.calls = 0

    def __call__(self, method: str, path: str, payload: dict | None = None, reason: str | None = None):
        url = API + path
        body = None if payload is None else json.dumps(payload).encode()
        for attempt in range(5):
            req = urllib.request.Request(url, data=body, method=method)
            req.add_header("Authorization", "Bot " + self.token)
            req.add_header("User-Agent", UA)
            if body is not None:
                req.add_header("Content-Type", "application/json")
            if reason:
                req.add_header("X-Audit-Log-Reason", urllib.parse.quote(reason, safe=""))
            try:
                self.calls += 1
                with urllib.request.urlopen(req, timeout=30) as handle:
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
                raise DiscordError(method, path, error.code, text) from None
        raise DiscordError(method, path, 0, "rate limited five times")


class DiscordError(Exception):
    def __init__(self, method: str, path: str, status: int, body: str) -> None:
        try:
            parsed = json.loads(body)
            message = parsed.get("message", body)
            errors = parsed.get("errors")
            if errors:
                message += " " + json.dumps(errors)[:400]
        except Exception:
            message = body[:400]
        super().__init__(f"{method} {path} -> {status}: {message}")


class Builder:
    def __init__(self, api: Discord, guild: dict, dry: bool) -> None:
        self.api = api
        self.guild = guild
        self.dry = dry
        self.guild_id = guild["id"]
        self.created: list[str] = []
        self.moved: list[str] = []
        self.kept: list[str] = []
        self.notes: list[str] = []
        self.channels = {c["name"].lower(): c for c in api("GET", f"/guilds/{self.guild_id}/channels")}
        roles = api("GET", f"/guilds/{self.guild_id}/roles")
        self.roles = {(r["name"]).lower(): r for r in roles}
        self.bot_id = api("GET", "/users/@me")["id"]

    # -- roles ------------------------------------------------------------

    def ensure_roles(self) -> None:
        # A new role arrives at the bottom of the movable stack, so create them
        # last-to-first and the display order comes out Maintainer -> Frame generation.
        for name, colour, hoist, mentionable, guild_perms in reversed(ROLES):
            existing = self.roles.get(name.lower())
            payload = {
                "name": name,
                "color": colour,
                "hoist": hoist,
                "mentionable": mentionable,
            }
            if existing:
                if self.dry:
                    self.kept.append(f"role {name}")
                    continue
                try:
                    updated = self.api("PATCH", f"/guilds/{self.guild_id}/roles/{existing['id']}", payload, "Savitar server build")
                    self.roles[name.lower()] = updated
                    self.kept.append(f"role {name}")
                except DiscordError as error:
                    self.notes.append(f"role {name}: kept, update refused ({error})")
                continue
            if guild_perms:
                payload["permissions"] = str(perm(*guild_perms))
            if self.dry:
                self.created.append(f"role {name}")
                continue
            try:
                created = self.api("POST", f"/guilds/{self.guild_id}/roles", payload, "Savitar server build")
            except DiscordError as error:
                if "permissions" not in payload:
                    raise
                # The bot may not hold a permission it is trying to grant.
                self.notes.append(f"role {name}: created without guild permissions ({error})")
                payload.pop("permissions")
                created = self.api("POST", f"/guilds/{self.guild_id}/roles", payload, "Savitar server build")
            self.roles[name.lower()] = created
            self.created.append(f"role {name}")

    def order_roles(self) -> None:
        if self.dry:
            return
        roles = self.api("GET", f"/guilds/{self.guild_id}/roles")
        movable = [r for r in roles if not r.get("managed") and r["name"] != "@everyone"]
        # A bot cannot place a role above its own, so lift its role over the block
        # it is about to arrange - the reorder is refused with Missing Permissions
        # while SavitarBot sits under the roles it just created.
        mine = next(
            (r for r in roles if r.get("managed") and (r.get("tags") or {}).get("bot_id") == self.bot_id),
            None,
        )
        if mine and mine["position"] <= len(movable):
            try:
                self.api(
                    "PATCH",
                    f"/guilds/{self.guild_id}/roles",
                    [{"id": mine["id"], "position": len(movable) + 2}],
                    "Savitar server build",
                )
                roles = self.api("GET", f"/guilds/{self.guild_id}/roles")
                movable = [r for r in roles if not r.get("managed") and r["name"] != "@everyone"]
            except DiscordError as error:
                self.notes.append(f"bot role could not be lifted above the new roles ({error})")
        wanted = [name for name, *_ in ROLES]
        top = [r["name"] for r in sorted(movable, key=lambda r: -r["position"]) if r["name"] not in wanted]
        order = top + [n for n in wanted if any(r["name"] == n for r in movable)]
        current = [r["name"] for r in sorted(movable, key=lambda r: -r["position"])]
        if current[: len(order)] == order:
            return
        by_name = {r["name"]: r for r in movable}
        positions = [{"id": by_name[name]["id"], "position": len(order) - i} for i, name in enumerate(order)]
        try:
            self.api("PATCH", f"/guilds/{self.guild_id}/roles", positions, "Savitar server build")
            self.notes.append("role order set: " + " > ".join(order))
        except DiscordError as error:
            self.notes.append(f"role order left alone ({error}) - drag them in Server Settings > Roles")

    # -- channels ---------------------------------------------------------

    def ensure_category(self, name: str, position: int) -> dict:
        existing = self.channels.get(name.lower())
        if existing and existing["type"] == 4:
            self.kept.append(f"category {name}")
            category = existing
        elif existing:
            self.notes.append(f"{name}: a channel with that name exists and is not a category")
            category = existing
        else:
            # The first category is currently called SAVITAR - rename it rather
            # than create a second one and leave an empty shell behind.
            placeholder = None
            if name == "COMMUNITY":
                for channel in self.channels.values():
                    if channel["type"] == 4 and channel["name"].upper() == "SAVITAR":
                        placeholder = channel
                        break
            if self.dry:
                self.created.append(f"category {name}")
                return {"id": "dry-" + name, "name": name, "type": 4, "position": position}
            if placeholder:
                category = self.api("PATCH", f"/channels/{placeholder['id']}", {"name": name, "position": position}, "Savitar server build")
                self.moved.append(f"category SAVITAR -> {name}")
            else:
                category = self.api(
                    "POST",
                    f"/guilds/{self.guild_id}/channels",
                    {"name": name, "type": 4, "position": position},
                    "Savitar server build",
                )
                self.created.append(f"category {name}")
        self.channels[name.lower()] = category
        if not self.dry and category.get("position") != position:
            self.api("PATCH", f"/channels/{category['id']}", {"position": position}, "Savitar server build")
        return category

    def ensure_channel(self, spec: dict, parent: dict, position: int) -> dict:
        name = spec["name"]
        # A forum is `type: 15`; every other room keeps the type its spec names.
        kind = 15 if spec.get("forum") else spec.get("type", 0)
        existing = self.channels.get(name.lower())

        # Discord refuses to turn a text channel into a forum, so the old room keeps
        # its history under ARCHIVE and the forum takes the name. Nothing is deleted:
        # the messages stay where they are, under a name that says they are retired.
        if existing and existing["type"] != kind:
            if kind == 15 and existing["type"] == 0:
                self.retire_text_room(name, existing)
                existing = None
            else:
                self.notes.append(
                    f"#{name}: exists as type {existing['type']}, wanted {kind} - left alone")
                return existing

        tags = [{"name": tag, "moderated": False} for tag in spec.get("tags", [])]
        if self.dry:
            if existing:
                self.kept.append(f"#{name}")
                return existing
            self.created.append(f"#{name}" + (" (forum)" if kind == 15 else ""))
            return {"id": "dry-" + name, "name": name, "type": kind, "parent_id": parent["id"]}
        if existing:
            changed = {k: v for k, v in {
                "name": name,
                "parent_id": parent["id"],
                "position": position,
                "topic": spec.get("topic"),
            }.items() if v is not None and existing.get(k) != v}
            if spec.get("forum"):
                # Tags are matched by name, so a tag already on the channel keeps its
                # id and only the missing ones are added - a rerun adds nothing.
                have = {t.get("name") for t in (existing.get("available_tags") or [])}
                extra = [t for t in tags if t["name"] not in have]
                if extra:
                    changed["available_tags"] = (existing.get("available_tags") or []) + extra
                if existing.get("default_sort_order") != 1:
                    changed["default_sort_order"] = 1
            if changed:
                existing = self.api("PATCH", f"/channels/{existing['id']}", changed, "Savitar server build")
                if "parent_id" in changed:
                    self.moved.append(f"#{name}")
                elif len(changed) > 1 or "name" not in changed:
                    self.kept.append(f"#{name}: updated ({', '.join(sorted(changed))})")
            else:
                self.kept.append(f"#{name}")
        else:
            payload = {"name": name, "type": kind, "parent_id": parent["id"], "position": position}
            if spec.get("topic"):
                payload["topic"] = spec["topic"]
            if spec.get("forum"):
                # Latest activity, so an answered request does not sink; the tags above
                # are what says whether it was answered.
                payload["default_sort_order"] = 1
                payload["available_tags"] = tags
            existing = self.api("POST", f"/guilds/{self.guild_id}/channels", payload, "Savitar server build")
            self.created.append(f"#{name}" + (" (forum)" if kind == 15 else ""))
        self.channels[name.lower()] = existing
        return existing

    def retire_text_room(self, name: str, channel: dict) -> None:
        """Move a text room into ARCHIVE under `<name>-archive`, read-only.

        A forum is a different channel type and Discord will not convert one, so the
        old room cannot become the forum. It is not replaced either: its history stays
        readable in ARCHIVE, and the forum is created fresh with the plain name.
        """
        if self.dry:
            if "category ARCHIVE" not in self.created:
                self.created.append("category ARCHIVE")
            self.moved.append(f"#{name} (text) -> ARCHIVE/#{name}-archive, #{name} becomes a forum")
            return
        archive = self.ensure_category("ARCHIVE", len(STRUCTURE))
        self.allow(archive, self.guild_id, READ, QUIET)
        moved = self.api(
            "PATCH",
            f"/channels/{channel['id']}",
            {"name": f"{name}-archive", "parent_id": archive["id"]},
            "Savitar server build",
        )
        self.allow(moved, self.guild_id, READ, QUIET)
        self.moved.append(f"#{name} (text) -> ARCHIVE/#{name}-archive")
        self.channels[f"{name}-archive"] = moved
        self.channels.pop(name.lower(), None)

    def allow(self, channel: dict, target_id: str, allow: tuple[str, ...], deny: tuple[str, ...]) -> None:
        if self.dry:
            return
        self.api(
            "PUT",
            f"/channels/{channel['id']}/permissions/{target_id}",
            {"type": 0, "allow": str(perm(*allow)), "deny": str(perm(*deny))},
            "Savitar server build",
        )

    def apply_permissions(self, category: dict, spec_category: dict, channel: dict, spec: dict) -> None:
        everyone = self.guild_id
        if spec.get("private"):
            # Hidden from everyone but the staff roles and the bot itself; a
            # channel-level VIEW deny beats the category's allow.
            self.allow(channel, everyone, (), ("VIEW_CHANNEL", "SEND_MESSAGES"))
            for name in ("Administrator", "Maintainer"):
                role = self.roles.get(name.lower())
                if role:
                    self.allow(channel, role["id"], SPEAKER, ())
            for role in self.roles.values():
                if (role.get("tags") or {}).get("bot_id") == self.bot_id:
                    self.allow(channel, role["id"], SPEAKER, ())
            return
        read_only = spec.get("read_only") or spec_category.get("read_only")
        if read_only:
            # Written on the channel as well as the category: a channel-level
            # overwrite wins over the category's, so a channel that already
            # carried a partial deny (from the first server build) would keep it.
            self.allow(channel, everyone, READ, QUIET)
        else:
            self.allow(channel, everyone, SEND, ())
        if spec.get("type", 0) == 2:
            self.allow(channel, everyone, ("VIEW_CHANNEL", "CONNECT", "SPEAK", "STREAM", "USE_VAD"), ())
        for role_name in spec.get("speakers", []):
            role = self.roles.get(role_name.lower())
            if role:
                self.allow(channel, role["id"], SPEAKER, ())
            else:
                self.notes.append(f"#{spec['name']}: no role called {role_name}")

    # -- guild polish -----------------------------------------------------

    def polish_guild(self) -> None:
        if self.dry:
            self.created.append("guild description / system channel")
            return
        payload: dict = {}
        if not self.guild.get("system_channel_id"):
            general = self.channels.get("general")
            if general:
                payload["system_channel_id"] = general["id"]
        icon = ROOT / "discord-icon.png"
        if not self.guild.get("icon") and icon.exists():
            data = icon.read_bytes()
            width, height = struct.unpack(">II", data[16:24])
            if width >= 128 and height >= 128:
                payload["icon"] = "data:image/png;base64," + base64.b64encode(data).decode()
        if payload:
            self.guild = self.api("PATCH", f"/guilds/{self.guild_id}", payload, "Savitar server build")
            self.notes.append("guild: " + ", ".join(payload))

    # -- community + onboarding -------------------------------------------

    def enable_community(self) -> None:
        start = self.channels.get("start-here")
        updates = self.channels.get("announcements")
        if not start or not updates:
            self.notes.append("community: #start-here or #announcements missing, skipped")
            return
        features = self.guild.get("features") or []
        if "COMMUNITY" in features:
            self.kept.append("community")
            return
        if self.dry:
            self.created.append("community feature")
            return
        payload = {
            "features": ["COMMUNITY"],
            "rules_channel_id": start["id"],
            "public_updates_channel_id": updates["id"],
        }
        # Community refuses to switch on while the guild is open to fresh
        # accounts: medium verification (registered > 5 minutes) and a content
        # filter are the two gates it asks for.
        if self.guild.get("verification_level", 0) < 2:
            payload["verification_level"] = 2
        if self.guild.get("explicit_content_filter", 0) < 2:
            # Community requires the filter to scan all members, not only those
            # without a role - level 1 is refused with
            # GUILD_EXPLICIT_CONTENT_FILTER_LEVEL_INSUFFICIENT.
            payload["explicit_content_filter"] = 2
        try:
            self.guild = self.api("PATCH", f"/guilds/{self.guild_id}", payload, "Savitar server build")
            self.created.append("community feature")
        except DiscordError as error:
            self.notes.append(f"community: refused ({error}) - enable it in Server Settings > Enable Community")

    def set_onboarding(self) -> None:
        if "COMMUNITY" not in (self.guild.get("features") or []):
            self.notes.append("onboarding: skipped, the guild is not a Community server")
            return
        if self.dry:
            self.created.append("onboarding prompts")
            return

        def option(raw: dict, index: int) -> dict:
            # The endpoint demands an id even for a prompt it has never seen;
            # any snowflake-shaped string is accepted and Discord assigns a real
            # one, so "0" is sent for each new prompt and option.
            out = {"id": str(index), "title": raw["title"]}
            if raw.get("description"):
                out["description"] = raw["description"]
            if raw.get("channel_ids"):
                ids = [self.channels[name]["id"] for name in raw["channel_ids"] if name in self.channels]
                if ids:
                    out["channel_ids"] = ids
            if raw.get("role_ids"):
                ids = []
                for name in raw["role_ids"]:
                    role = self.roles.get(name.lower())
                    if role:
                        ids.append(role["id"])
                    else:
                        self.notes.append(f"onboarding: no role called {name}")
                if ids:
                    out["role_ids"] = ids
            return out

        prompts = []
        for prompt_index, prompt in enumerate(ONBOARDING_PROMPTS):
            options = [option(o, option_index) for option_index, o in enumerate(prompt["options"])]
            prompts.append(
                {
                    "id": str(prompt_index),
                    "title": prompt["title"],
                    "single_select": prompt["single_select"],
                    "required": prompt["required"],
                    "in_onboarding": prompt["in_onboarding"],
                    "type": prompt["type"],
                    "options": options,
                }
            )
        defaults = [self.channels[n]["id"] for n in DEFAULT_CHANNELS if n in self.channels]
        payload = {"enabled": True, "mode": 1, "default_channel_ids": defaults, "prompts": prompts}
        try:
            self.api("PUT", f"/guilds/{self.guild_id}/onboarding", payload, "Savitar server build")
            self.created.append("onboarding prompts")
        except DiscordError as error:
            self.notes.append(f"onboarding: refused ({error}) - set the prompts in Server Settings > Onboarding")

    # -- the report webhook ---------------------------------------------

    def ensure_report_webhook(self) -> None:
        """Create `Savitar reports` on the forum and write its URL to the file.

        The Worker pings `#bug-reports` through a webhook named here, and its URL is
        `reporting/.report-webhook.txt`. That room was a text channel before it became
        a forum, so the webhook it had then is still attached to
        `#bug-reports-archive`, where nobody looks: a file copied before the move
        points at a dead room and the ping silently lands nowhere. Creating the one on
        the forum, deleting the leftover in ARCHIVE and writing the URL is what keeps
        the file and the channel together. The URL is never printed - it is a secret.
        """
        forum = self.channels.get(REPORT_CHANNEL)
        if not forum:
            self.notes.append(f"report webhook: #{REPORT_CHANNEL} is missing, skipped")
            return
        hook = next(
            (h for h in self.api("GET", f"/channels/{forum['id']}/webhooks")
             if h["name"] == REPORT_WEBHOOK),
            None,
        )

        archive = self.channels.get(REPORT_ARCHIVE)
        stale = []
        if archive:
            stale = [h for h in self.api("GET", f"/channels/{archive['id']}/webhooks")
                     if h["name"] == REPORT_WEBHOOK]
        for old in stale:
            if self.dry:
                self.moved.append(f"webhook {REPORT_WEBHOOK}: #{REPORT_ARCHIVE} (would be deleted)")
                continue
            self.api("DELETE", f"/webhooks/{old['id']}", reason="Savitar server build")
            self.moved.append(f"webhook {REPORT_WEBHOOK}: #{REPORT_ARCHIVE} (deleted)")

        if hook is None:
            if self.dry:
                self.created.append(f"webhook {REPORT_WEBHOOK} on #{REPORT_CHANNEL}")
                self.created.append("reporting/.report-webhook.txt (would be written)")
                return
            hook = self.api(
                "POST",
                f"/channels/{forum['id']}/webhooks",
                {"name": REPORT_WEBHOOK},
                "Savitar server build",
            )
            self.created.append(f"webhook {REPORT_WEBHOOK} on #{REPORT_CHANNEL}")
        else:
            self.kept.append(f"webhook {REPORT_WEBHOOK} on #{REPORT_CHANNEL}")

        url = (hook.get("url") or "").strip()
        if not url:
            self.notes.append("report webhook: Discord returned no URL, file left alone")
            return
        current = REPORT_WEBHOOK_FILE.read_text(encoding="utf-8").strip() \
            if REPORT_WEBHOOK_FILE.exists() else ""
        if current == url:
            self.kept.append("reporting/.report-webhook.txt")
            return
        if self.dry:
            self.created.append("reporting/.report-webhook.txt (would be written)")
            return
        REPORT_WEBHOOK_FILE.parent.mkdir(parents=True, exist_ok=True)
        REPORT_WEBHOOK_FILE.write_text(url + "\n", encoding="utf-8")
        self.created.append("reporting/.report-webhook.txt")

    # -- welcome post ------------------------------------------------------

    def welcome(self) -> None:
        start = self.channels.get("start-here")
        if not start or self.dry:
            return
        try:
            messages = self.api("GET", f"/channels/{start['id']}/messages?limit=50")
        except DiscordError as error:
            self.notes.append(f"#start-here: cannot read messages ({error})")
            return
        if any(m.get("author", {}).get("id") == self.bot_id for m in messages):
            self.kept.append("#start-here welcome post")
            return
        text = WELCOME
        for name in ("announcements", "changelog", "support", "feature-requests"):
            if name in self.channels:
                text = text.replace(f"<#{name}>", f"<#{self.channels[name]['id']}>")
        self.api("POST", f"/channels/{start['id']}/messages", {"content": text}, "Savitar server build")
        self.created.append("#start-here welcome post")

    # -- run ---------------------------------------------------------------

    def run(self, community: bool) -> None:
        self.ensure_roles()
        self.order_roles()
        category_map: dict[str, dict] = {}
        placed: list[tuple[dict, dict, dict, dict]] = []
        for cat_position, category_spec in enumerate(STRUCTURE):
            category = self.ensure_category(category_spec["name"], cat_position)
            category_map[category_spec["name"]] = category
            for channel_position, channel_spec in enumerate(category_spec["channels"]):
                channel = self.ensure_channel(channel_spec, category, channel_position)
                placed.append((category_spec, category, channel_spec, channel))
        if not self.dry:
            for category_spec, category, channel_spec, channel in placed:
                self.apply_permissions(category, category_spec, channel, channel_spec)
            for category_spec in STRUCTURE:
                if category_spec.get("read_only"):
                    self.allow(category_map[category_spec["name"]], self.guild_id, READ, QUIET)
        self.ensure_report_webhook()
        self.polish_guild()
        if community:
            self.enable_community()
            self.set_onboarding()
        self.welcome()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dry", action="store_true", help="print the plan, change nothing")
    parser.add_argument("--community", action="store_true", help="enable Community and write onboarding prompts")
    args = parser.parse_args()

    load_env()
    token = os.environ.get("DISCORD_TOKEN", "").strip()
    guild_id = os.environ.get("DISCORD_GUILD_ID", "").strip()
    if not token:
        print("DISCORD_TOKEN is missing from .env", file=sys.stderr)
        return 2
    if not guild_id:
        print("DISCORD_GUILD_ID is missing from .env", file=sys.stderr)
        return 2

    api = Discord(token)
    guild = api("GET", f"/guilds/{guild_id}")
    builder = Builder(api, guild, args.dry)
    print(f"bot      : {api('GET', '/users/@me')['username']}")
    print(f"guild    : {guild['name']} ({guild['id']})")
    print(f"channels : {len(builder.channels)} before, {len(ROLES)} roles")
    builder.run(args.community)

    for label, items in (("created", builder.created), ("moved", builder.moved), ("kept", builder.kept)):
        if items:
            print(f"\n{label} ({len(items)}):")
            for item in items:
                print(f"  {item}")
    if builder.notes:
        print("\nnotes:")
        for note in builder.notes:
            print(f"  {note}")

    if not args.dry:
        out = ROOT / ".discord" / "guild.json"
        out.parent.mkdir(exist_ok=True)
        channels = api("GET", f"/guilds/{guild_id}/channels")
        roles = api("GET", f"/guilds/{guild_id}/roles")
        out.write_text(
            json.dumps(
                {
                    "guild": guild_id,
                    "channels": {c["name"]: c["id"] for c in channels},
                    "categories": {c["name"]: c["id"] for c in channels if c["type"] == 4},
                    "roles": {r["name"]: r["id"] for r in roles},
                },
                indent=2,
            )
            + "\n",
            encoding="utf-8",
        )
        print(f"\n{api.calls} API calls; ids written to .discord/guild.json")
    print("dry run - nothing was changed" if args.dry else "done")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
