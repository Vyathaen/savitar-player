# Savitar Reports

The receiving end of the player's bug report button, and the inbox it is triaged in.

- **Site:** `savitar-reports` (Freebuff Sites). Preview: <https://savitar-reports-wsv2ws-preview.freebuff.site>.
- **Worker:** `worker.js`, bindings `DB` (D1) and `FILES` (R2), assets in `public/`.
- **Manifest:** `deploy.json`, deployed with the Sites deployer against `preview` or `production`.

## What a report carries

The card in the player sends one JSON post to `POST /api/report`:

| field | |
| -- | -- |
| `description` | what the user typed, at least a sentence |
| `version`, `stage` | the build, and whether it is a dev build |
| `platform`, `gpu` | Windows version, architecture, core count; GPU model, vendor, kind and driver build - the same four facts the diagnostics file prints |
| `settings` | the player's preferences, with `LastFolder`, `RecentFiles` and `ExportKey` removed |
| `log`, `diagnostics` | the last 200 log lines and `diagnostics.txt` |
| `screenshot` | optional base64 JPEG of the player window, at most 1600 px wide |
| `contact` | optional text the reporter leaves so an answer can reach them - a Discord name or an e-mail, empty means anonymous |

**The log is safe by construction.** `app.log` and `diagnostics.txt` are written through
`LogSafe`: a media file is `D:\…\<file>.mkv`, the profile is `%USERPROFILE%`, the machine is
`%COMPUTERNAME%`, addresses are `<address>`. Nothing is scrubbed on the way out - a scrubber at
this end would only hide a leak that should never have been written. `SettingsJson` drops the
three settings fields that name what somebody owns.

## The inbox

`/` is the dashboard. It is one person's, so access is one secret:

1. `ADMIN_TOKEN` is set as a Sites secret (Sites → Secrets, or `sites_set_secret`). Rotating it
   signs everyone out, because the cookie holds an HMAC of a fixed message under that secret.
2. The admin token for the preview environment is in `reporting/.admin-token.txt` on the owner's
   machine, and that path is in `.gitignore`. It is **not** in this repository and must not be.
3. Paste it into the login box: the Worker sets an `HttpOnly; Secure; SameSite=Strict` cookie for
   30 days. Without the secret, login fails closed (503).

The dashboard lists reports by status (`new`, `triaged`, `fixed`, `wontfix`, `duplicate`) and
opens one at a time: description, platform, GPU, settings, the log and diagnostics with a copy
button, the screenshot, the contact line when one was given, and a note field. Marking a report moves to the next untriaged one.
Keys: `j` / `k` move, `t` triaged, `f` fixed.

## The public tracker

A report lands here; a *bug* becomes public on purpose. `github/` holds the issue form and the
one-time setup for `Vyathaen/savitar-player-reports` - an issues-only repository with no player
code - and **Publish an issue** in the detail pane opens a prefilled new-issue page in the browser
the dashboard is already signed in to. The description, version, platform, GPU and the report id go
into the body; the settings, log and diagnostics are copied to the clipboard to be pasted under the
fold, because a URL carrying a few kilobytes of log is refused. The reporter stays anonymous - the
issue is filed by the owner. Screenshots are never published by that button: the picture is the
reporter's film.

## API

| route | |
| -- | -- |
| `POST /api/report` | intake; rate limited to 6 per address per hour |
| `GET /api/session` | whether an admin token is configured and whether this browser is signed in |
| `POST /api/login`, `POST /api/logout` | the cookie |
| `GET /api/reports?status=` | list, with counts per status |
| `GET /api/reports/:id` | one report, full text |
| `GET /api/reports/:id/screenshot` | the JPEG from R2 |
| `PATCH /api/reports/:id` | `{status, note}`; same-origin only |

Intake is anonymous by design: the only thing kept about a sender is a salted hash of the
address, used for the rate limit and nothing else. Screenshots live in R2 under `reports/<id>`;
everything else is one D1 row.

## The ping

An accepted report also pings `#bug-reports`, so the owner hears about one without refreshing the
inbox. `announce()` posts to `DISCORD_REPORT_WEBHOOK` - a webhook named "Savitar reports", whose
URL is in `reporting/.report-webhook.txt` (gitignored, never printed) - and the post rides
`ctx.waitUntil`, so intake answers before Discord does.

`#bug-reports` is a **forum** (2026-11-30), not a chat room, so the webhook belongs to the forum:
`bench/discord-server.py` owns `Savitar reports` - it creates the webhook on the forum when it is
missing, deletes the copy a channel move left on `#bug-reports-archive` (where nobody looks), and
writes its URL to `.report-webhook.txt` - so a rerun after any move leaves the file pointing at the
room the pings actually reach. A run prints whether it created, kept or deleted, never the URL.
The secret must be the URL in `.report-webhook.txt` as it stands now.

**The ping says only what a public channel may see**: the report id, the build and stage, and the
GPU. Never the description, the log, the screenshot or the contact line - the contact exists for a
private answer.

Four things about that channel, all learned the hard way:

- **A forum takes no plain message.** A webhook post there has to open a thread, so `announce()`
  sends `thread_name` (`#id · version · GPU`) whenever `DISCORD_REPORT_FORUM=1` - the flag that
  says the webhook points at a forum. Without it the post is refused and the ping is a log line
  instead of a notification. A forum thread is one report per post, which is the shape the
  channel was always meant to have. Verified by executing the forum's webhook with a
  `thread_name`: `200` with both `channel_id` (the new thread) and `id`, then the test thread
  deleted.
- **A bare `User-Agent` is refused before the webhook is read.** Tested from a shell, a POST
  carrying `python-urllib`'s default came back `403` with Discord's edge body
  `{"code": 1010}`, which reads as a bad payload and is not one - the same body went through
  once the request named itself. A Worker's `fetch` sets its own, so this only bites a manual
  test.

- The post is sent with `?wait=true` and a non-2xx is logged. In a channel where `@everyone` may
  not send, Discord silently strips **embeds** from a webhook message - the trap
  `bench/discord-release.py` hit, which is why releases post as the bot - and the ping is plain
  content for that reason. A `204` would hide any remaining stripping; the create response is
  what Discord actually stored, and it came back with the text intact.
- `GET /channels/{id}/messages` reads *every* message back with `content: ""`, the bot's own
  included, because `SavitarBot` has no Message Content intent. That is the reader, not the
  message: a create response carrying the full text and an empty read-back are the same message,
  so never conclude a ping is empty from a channel read-back.

## Deploying

```
sites_deploy(siteId, environment, manifestPath: "reporting/deploy.json")
```

The secrets are `ADMIN_TOKEN` (the inbox) and `DISCORD_REPORT_WEBHOOK` (the ping), and the plain
variable `DISCORD_REPORT_FORUM` = `1` says that webhook points at the forum, so the ping opens a
thread (leave it unset for a text channel, where `thread_name` is not sent).

Deploy first, then set the secrets: a binding only exists once its environment has a deployment.
After a code change, deploy again - the secrets survive.

The `contact` column was added to an existing table with `ALTER TABLE ... ADD COLUMN` inside
`db()`, guarded by `PRAGMA table_info`, so a deploy on top of a live database migrates itself.
