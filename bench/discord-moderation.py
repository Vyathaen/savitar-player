#!/usr/bin/env python3
"""Moderation for the Savitar Media server, with no third-party bot.

A bot token cannot add another bot to a guild - that is an OAuth screen a person
has to approve - so this does the two things the API does allow:

  1. **Guild hardening.** `@everyone` loses `MENTION_EVERYONE` and
     `CREATE_INSTANT_INVITE`, and the chat channels get a slowmode, so a raid
     cannot mass-ping, spam invites or flood a channel.
  2. **AutoMod rules**, if the guild exposes the endpoint: spam, mention spam,
     slurs and profanity from Discord's own presets, and invite links. Every
     catch goes to `#mod-log` (private to staff, made by
     `bench/discord-server.py`); `Maintainer` is exempt.
  3. **Membership screening**, the front door: the rules to accept, and one
     multiple-choice question about where the player was heard of (2026-11-30).
     A question is not a bot gate - a self-bot answers a tap as fast as a person,
     and a bot account joins by OAuth and never sees the form - it is what a
     member walks through before they can talk, and the terms field is the part
     that does the work. Discord gates every field type except `TERMS` behind the
     `MEMBER_VERIFICATION_MANUAL_APPROVAL` feature, which turns each join into an
     application someone has to approve, so the question is only sent when the
     guild already carries that feature and skipped (loudly) when it does not.

The route is `/guilds/{id}/auto-moderation/rules`, not `/automod/rules`: the
short spelling 404s with Discord's own route-not-found body (`{"message": "404:
Not Found", "code": 0}`), which for a session read as "the guild has not been
provisioned for AutoMod yet" and sent two rounds of this script chasing a client
toggle that changed nothing (2026-11-30). A rule whose trigger that guild already
carries is left alone, so Discord's own
"Block Mention Spam" in the UI does not end up beside ours.

    uv run python bench/discord-moderation.py --dry
    uv run python bench/discord-moderation.py
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
API = "https://discord.com/api/v10"
UA = "SavitarSetup/1.0 (+https://github.com/Vyathaen)"

MENTION_EVERYONE = 1 << 17
CREATE_INSTANT_INVITE = 1 << 0

# trigger types: 1 KEYWORD, 3 SPAM, 4 KEYWORD_PRESET, 5 MENTION_SPAM
# action types:  1 BLOCK_MESSAGE, 2 SEND_ALERT_MESSAGE, 3 TIMEOUT
# preset ids:    1 PROFANITY, 2 SEXUAL_CONTENT, 3 SLURS
RULES = [
    {"name": "Spam", "trigger_type": 3, "trigger_metadata": {}, "timeout": 600},
    {
        "name": "Mention spam",
        "trigger_type": 5,
        "trigger_metadata": {"mention_total_limit": 6, "mention_raid_protection": True},
        "timeout": 300,
    },
    # One preset rule only: Discord answers a second with
    # AUTO_MODERATION_MAX_RULES_OF_TYPE_EXCEEDED ("Maximum number of rules with
    # trigger type 4 is 1"), so slurs and profanity share a rule rather than one of
    # them silently not existing. Preset ids: 1 PROFANITY, 3 SLURS.
    {
        "name": "Slurs and profanity",
        "trigger_type": 4,
        "trigger_metadata": {"presets": [3, 1], "allow_list": []},
        "timeout": 3600,
    },
    {
        "name": "Invite links",
        "trigger_type": 1,
        "trigger_metadata": {
            "keyword_filter": ["*discord.gg/*", "*discord.com/invite/*", "*discordapp.com/invite/*"],
            "regex_patterns": [],
        },
        "timeout": None,
    },
]

SLOWMODE = {"general": 10, "introductions": 30, "showcase": 30, "off-topic": 10}

# Two spellings circulate for this one; only this one is served.
AUTOMOD = "/auto-moderation/rules"

# Membership screening. The description is the one line shown above the form.
SCREENING_DESCRIPTION = (
    "Savitar Player is a free video player for Windows, made by one person. "
    "Release notes, setup help and bug reports from the people who use it."
)
SCREENING_TERMS_LABEL = "Server rules"
SCREENING_TERMS = [
    "I've read #start-here: no piracy links, no requests for copyrighted files, "
    "support questions go to #support.",
]
SCREENING_QUESTION_LABEL = "How did you find the player?"
SCREENING_CHOICES = ["A search engine", "A video", "A friend", "The website", "Other"]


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

    def __call__(self, method: str, path: str, payload: dict | None = None, reason: str | None = None):
        body = None if payload is None else json.dumps(payload).encode()
        request = urllib.request.Request(API + path, data=body, method=method)
        request.add_header("Authorization", "Bot " + self.token)
        request.add_header("User-Agent", UA)
        if body is not None:
            request.add_header("Content-Type", "application/json")
        if reason:
            request.add_header("X-Audit-Log-Reason", reason)
        try:
            with urllib.request.urlopen(request, timeout=30) as handle:
                raw = handle.read()
                return json.loads(raw) if raw else None
        except urllib.error.HTTPError as error:
            raise ApiError(error.code, error.read().decode("utf-8", "replace")) from None


class ApiError(Exception):
    def __init__(self, status: int, body: str) -> None:
        self.status = status
        super().__init__(f"{status}: {body[:300]}")


def harden(api: Api, guild: str, channel_ids: dict, dry: bool) -> None:
    roles = api("GET", f"/guilds/{guild}/roles")
    everyone = next(r for r in roles if r["id"] == guild)
    current = int(everyone["permissions"])
    hardened = current & ~(MENTION_EVERYONE | CREATE_INSTANT_INVITE)
    if hardened == current:
        print("  @everyone: already without mass-ping and invites")
    elif dry:
        print("  @everyone: would drop MENTION_EVERYONE and CREATE_INSTANT_INVITE")
    else:
        api("PATCH", f"/guilds/{guild}/roles/{guild}", {"permissions": str(hardened)}, "Savitar moderation")
        print("  @everyone: dropped MENTION_EVERYONE and CREATE_INSTANT_INVITE")

    for name, seconds in SLOWMODE.items():
        channel = channel_ids.get(name)
        if not channel:
            continue
        if dry:
            print(f"  #{name}: would set slowmode {seconds}s")
            continue
        api("PATCH", f"/channels/{channel}", {"rate_limit_per_user": seconds}, "Savitar moderation")
        print(f"  #{name}: slowmode {seconds}s")


def screening_shape(fields: list) -> list:
    """What a form is, ignoring the server's own ids and order-free extras."""
    shape = []
    for field in fields or []:
        shape.append(
            (
                field.get("field_type"),
                (field.get("label") or "").strip(),
                bool(field.get("required")),
                tuple(field.get("values") or field.get("choices") or []),
            )
        )
    return shape


def screening(api: Api, guild: str, dry: bool) -> None:
    """The rules someone accepts before they can post, plus one question."""
    try:
        info = api("GET", f"/guilds/{guild}")
    except ApiError as error:
        print(f"  screening: cannot read the guild ({error})")
        return

    features = set(info.get("features") or [])
    gate = "MEMBER_VERIFICATION_GATE_ENABLED" in features
    manual = "MEMBER_VERIFICATION_MANUAL_APPROVAL" in features

    fields: list[dict] = [
        {
            "field_type": "TERMS",
            "label": SCREENING_TERMS_LABEL,
            "values": SCREENING_TERMS,
            "required": True,
        }
    ]
    if manual:
        fields.append(
            {
                "field_type": "MULTIPLE_CHOICE",
                "label": SCREENING_QUESTION_LABEL,
                "choices": SCREENING_CHOICES,
                "required": True,
            }
        )
    else:
        print("  screening: question skipped - Discord only allows field types other than TERMS")
        print("             under MEMBER_VERIFICATION_MANUAL_APPROVAL, which turns every join")
        print("             into an application to approve by hand")

    try:
        current = api("GET", f"/guilds/{guild}/member-verification")
    except ApiError as error:
        if error.status != 404:
            raise
        current = None

    same_form = current is not None and screening_shape(current.get("form_fields")) == screening_shape(fields)
    same_text = current is not None and current.get("description") == SCREENING_DESCRIPTION
    if gate and same_form and same_text:
        print("  screening: already there")
        return

    if dry:
        state = "already on" if gate else "would be turned on"
        print(f"  screening: {state}, {len(fields)} field(s), description {len(SCREENING_DESCRIPTION)} chars")
        for field in fields:
            detail = field.get("choices") or field.get("values") or []
            print(f"    {field['field_type']}: {field['label']} - {len(detail)} {'choices' if field.get('choices') else 'rule(s)'}")
        return

    try:
        result = api(
            "PATCH",
            f"/guilds/{guild}/member-verification",
            {"enabled": True, "description": SCREENING_DESCRIPTION, "form_fields": fields},
            "Savitar moderation",
        )
    except ApiError as error:
        print(f"  screening: refused ({error})")
        print("             the gate is switched on under Server Settings > Safety Setup;")
        print("             turn Membership Screening on there once, then rerun this script")
        return

    written = screening_shape((result or {}).get("form_fields"))
    print(f"  screening: on, {len(written)} field(s) written")
    for field_type, label, required, detail in written:
        print(f"    {field_type}: {label} ({len(detail)} entries, {'required' if required else 'optional'})")


def signature(rule: dict) -> tuple:
    """What a rule watches, for spotting one the guild already has."""
    trigger = rule.get("trigger_type")
    metadata = rule.get("trigger_metadata") or {}
    if trigger == 4:
        return (trigger, tuple(sorted(metadata.get("presets") or [])))
    return (trigger,)


def automod(api: Api, guild: str, mod_log: str | None, maintainer: str | None, dry: bool) -> None:
    try:
        current = api("GET", f"/guilds/{guild}{AUTOMOD}")
    except ApiError as error:
        if error.status in (403, 404):
            print(f"  automod: refused ({error.status}) - the bot needs MANAGE_GUILD, and the route is")
            print("           /auto-moderation/rules; nothing was changed")
            return
        raise
    by_name = {r["name"]: r for r in current}
    # A preset rule is only "that trigger" for its own presets: slurs and profanity
    # are both trigger 4, and keying on the trigger alone skipped the second one.
    triggers = {signature(r): r for r in current}
    if not mod_log:
        print("  automod: skipped, no #mod-log")
        return
    for rule in RULES:
        actions = [{"type": 1}, {"type": 2, "metadata": {"channel_id": mod_log}}]
        if rule["timeout"]:
            actions.append({"type": 3, "metadata": {"duration_seconds": rule["timeout"]}})
        payload = {
            "name": rule["name"],
            "event_type": 1,
            "trigger_type": rule["trigger_type"],
            "trigger_metadata": rule["trigger_metadata"],
            "actions": actions,
            "enabled": True,
            "exempt_roles": [maintainer] if maintainer else [],
            "exempt_channels": [],
        }
        if rule["name"] in by_name:
            print(f"  {rule['name']}: already there")
            continue
        if rule["trigger_type"] == 4:
            # The one preset rule the guild is allowed: if ours is already there
            # under an older name or with fewer presets, widen it instead of
            # asking Discord for a second one it will refuse.
            ours = next((r for r in current if r.get("trigger_type") == 4), None)
            if ours is not None:
                wanted = list(rule["trigger_metadata"]["presets"])
                have = list((ours.get("trigger_metadata") or {}).get("presets") or [])
                if sorted(wanted) == sorted(have) and ours["name"] == rule["name"]:
                    print(f"  {rule['name']}: already there")
                    continue
                merged = sorted(set(wanted) | set(have))
                if dry:
                    print(f"  {rule['name']}: would become '{rule['name']}' with presets {merged}")
                    continue
                api("PATCH", f"/guilds/{guild}{AUTOMOD}/{ours['id']}",
                    {"name": rule["name"], "trigger_metadata": {"presets": merged, "allow_list": []}},
                    "Savitar moderation")
                print(f"  {rule['name']}: widened '{ours['name']}' to presets {merged}")
                continue

        if signature(rule) in triggers:
            # Same trigger, someone else's rule - Discord's own mention-spam block is
            # the case, created the first time the AutoMod page is opened. It blocks
            # and stops there: no alert in #mod-log, no raid protection, no exemption
            # for staff. Fold ours into it rather than leaving half the protection
            # switched off, keeping its name so the history reads the same.
            existing = triggers[signature(rule)]
            if dry:
                print(f"  {rule['name']}: would add the alert and exemption to '{existing['name']}'")
                continue
            try:
                api("PATCH", f"/guilds/{guild}{AUTOMOD}/{existing['id']}",
                    {k: v for k, v in payload.items() if k != "name"}, "Savitar moderation")
                print(f"  {rule['name']}: folded into '{existing['name']}'")
                continue
            except ApiError as error:
                # Discord's own system rule cannot be edited through the API (404 on
                # its own id, while the collection answers 200). A rule that watches
                # the trigger and alerts is still worth having beside it.
                if error.status not in (400, 403, 404):
                    raise
                print(f"  {rule['name']}: '{existing['name']}' cannot be edited ({error.status}), adding ours beside it")

        if dry:
            print(f"  {rule['name']}: would create (trigger {rule['trigger_type']})")
            continue
        try:
            api("POST", f"/guilds/{guild}{AUTOMOD}", payload, "Savitar moderation")
        except ApiError as error:
            # Discord refuses a timeout on some guilds (AUTO_MODERATION_ACTION_TYPE_
            # DISALLOWED, 400) while allowing the block and the alert. A rule that
            # deletes the message is worth more than no rule, so retry without it.
            if "AUTO_MODERATION_ACTION_TYPE_DISALLOWED" not in str(error) or rule["timeout"] is None:
                raise
            payload["actions"] = [a for a in actions if a["type"] != 3]
            api("POST", f"/guilds/{guild}{AUTOMOD}", payload, "Savitar moderation")
            print(f"  {rule['name']}: created without the timeout (Discord refused it here)")
            continue
        print(f"  {rule['name']}: created")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dry", action="store_true")
    args = parser.parse_args()

    load_env()
    token = os.environ.get("DISCORD_TOKEN", "").strip()
    guild = os.environ.get("DISCORD_GUILD_ID", "").strip()
    ids_path = ROOT / ".discord" / "guild.json"
    if not token or not guild or not ids_path.exists():
        print("need DISCORD_TOKEN, DISCORD_GUILD_ID and .discord/guild.json", file=sys.stderr)
        return 2
    ids = json.loads(ids_path.read_text(encoding="utf-8"))
    channels = ids.get("channels") or {}
    roles = ids.get("roles") or {}

    api = Api(token)
    print(f"{'dry run - ' if args.dry else ''}moderation")
    harden(api, guild, channels, args.dry)
    screening(api, guild, args.dry)
    automod(api, guild, channels.get("mod-log"), roles.get("Maintainer"), args.dry)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
