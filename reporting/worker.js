// Savitar Reports - the receiving end of the player's bug-report button.
//
// A report arrives from the player over plain HTTPS and carries nothing but what
// the report card showed the user before it was sent: their words, the build, the
// platform, the settings block, the redacted log tail and dashes, and an optional
// screenshot. There is no account, no cookie and no identifier - the only thing
// kept about the sender is a salted hash of the address, used to rate limit.
//
// The inbox is one person's, so it is one secret: ADMIN_TOKEN. Logging in with it
// sets an HttpOnly cookie holding an HMAC of a fixed message under that secret, so
// the check is stateless and rotating the secret signs everyone out. Until the
// secret exists every login fails closed.

const MAX_BODY = 6 * 1024 * 1024;          // the whole JSON post, screenshot included
const MAX_TEXT = 400_000;                   // log + diagnostics together, after the client's own caps
const MAX_SHOT = 3_500_000;                 // base64 characters, about 2.6 MB of bytes
const RATE_LIMIT = 6;                       // reports per address per hour
const STATUSES = new Set(["new", "triaged", "fixed", "wontfix", "duplicate"]);
const COOKIE = "sr_admin";
const SESSION_DAYS = 30;

let schemaReady = null;

function db(env) {
  if (!schemaReady) {
    schemaReady = (async () => {
      await env.DB.batch([
      env.DB.prepare(`CREATE TABLE IF NOT EXISTS reports (
        id TEXT PRIMARY KEY,
        created_at INTEGER NOT NULL,
        status TEXT NOT NULL DEFAULT 'new',
        description TEXT NOT NULL,
        version TEXT,
        stage TEXT,
        platform TEXT,
        gpu TEXT,
        settings TEXT,
        log TEXT,
        diagnostics TEXT,
        shot_key TEXT,
        shot_type TEXT,
        note TEXT,
        ip_hash TEXT
      )`),
      env.DB.prepare(`CREATE INDEX IF NOT EXISTS reports_created ON reports (created_at DESC)`),
      env.DB.prepare(`CREATE INDEX IF NOT EXISTS reports_status ON reports (status)`),
      env.DB.prepare(`CREATE TABLE IF NOT EXISTS hits (ip_hash TEXT NOT NULL, ts INTEGER NOT NULL)`),
      env.DB.prepare(`CREATE INDEX IF NOT EXISTS hits_ip ON hits (ip_hash, ts)`),
      ]);

      // `contact` arrived after the first reports did: the CREATE above only
      // covers a fresh database, so an existing one gets the column once. A
      // duplicate-column error is the "already there" case and is ignored.
      try {
        await env.DB.prepare("ALTER TABLE reports ADD COLUMN contact TEXT").run();
      } catch {
        // already there
      }
    })().catch((error) => {
      schemaReady = null;
      throw error;
    });
  }
  return schemaReady;
}

// The owner is not watching the inbox, so one line in the server is what tells him
// a report exists. It carries the id, the build and the GPU and nothing the reporter
// typed: the channel is public, and the description, the log and the picture stay in
// the inbox until a bug is published on purpose (2026-11-30).
async function announce(env, row) {
  const url = (env.DISCORD_REPORT_WEBHOOK || "").trim();
  if (!url) return;
  try {
    const content = `**New report #${row.id}** · ${row.version}${row.stage ? ` (${row.stage})` : ""}`
      + ` · ${row.gpu || "GPU not reported"}`
      + (row.contact ? " · a way to reply was left" : "");
    const body = { content, allowed_mentions: { parse: [] } };
    // `#bug-reports` is a forum, and a forum takes no plain message: a webhook post
    // there has to open a thread, and the thread title is what the forum list shows.
    // `DISCORD_REPORT_FORUM=1` says the webhook points at one (2026-11-30).
    if ((env.DISCORD_REPORT_FORUM || "").trim()) {
      body.thread_name = (`#${row.id} · ${row.version}${row.gpu ? ` · ${row.gpu}` : ""}`).slice(0, 100);
    }
    // `wait=true` so Discord answers with what it stored: a webhook in a channel
    // where `@everyone` may not send accepts the post and can quietly drop parts of
    // it, and a 204 would hide that.
    const response = await fetch(url + "?wait=true", {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(body),
      signal: AbortSignal.timeout(5000),
    });
    if (!response.ok) console.log(`announce: ${response.status} ${(await response.text()).slice(0, 200)}`);
  } catch (error) {
    console.log("announce failed: " + String(error).slice(0, 200));
  }
}

function json(body, status = 200, extra = {}) {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "no-store",
      "x-content-type-options": "nosniff",
      ...extra,
    },
  });
}

const enc = new TextEncoder();

async function digest(value) {
  const bytes = await crypto.subtle.digest("SHA-256", enc.encode(value));
  return [...new Uint8Array(bytes)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

async function hmac(secret, message) {
  const key = await crypto.subtle.importKey(
    "raw", enc.encode(secret), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const sig = await crypto.subtle.sign("HMAC", key, enc.encode(message));
  return [...new Uint8Array(sig)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

function equal(a, b) {
  if (typeof a !== "string" || typeof b !== "string" || a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

function cookieValue(request, name) {
  const header = request.headers.get("cookie") || "";
  for (const part of header.split(";")) {
    const eq = part.indexOf("=");
    if (eq < 0) continue;
    if (part.slice(0, eq).trim() === name) return part.slice(eq + 1).trim();
  }
  return "";
}

async function isAdmin(request, env) {
  const token = (env.ADMIN_TOKEN || "").trim();
  if (!token) return false;
  const value = cookieValue(request, COOKIE);
  if (!value) return false;
  return equal(value, await hmac(token, "savitar-reports-admin-v1"));
}

// Every mutation is same-origin and carries the header the dashboard sends; a
// SameSite=Strict cookie already blocks a cross-site form post, and this blocks
// the rest without pretending to be a CSRF token exchange.
function sameOrigin(request) {
  const origin = request.headers.get("origin");
  if (!origin) return false;
  try {
    return new URL(origin).host === new URL(request.url).host;
  } catch {
    return false;
  }
}

function text(value, cap) {
  if (typeof value !== "string") return "";
  return value.length > cap ? value.slice(0, cap) : value;
}

function validId(value) {
  return typeof value === "string" && /^[0-9a-f]{16}$/.test(value);
}

function newId() {
  const bytes = crypto.getRandomValues(new Uint8Array(8));
  return [...bytes].map((b) => b.toString(16).padStart(2, "0")).join("");
}

async function rateLimited(request, env) {
  const address = request.headers.get("cf-connecting-ip") || "unknown";
  const ipHash = (await digest("savitar-reports:" + address)).slice(0, 32);
  const hourAgo = Date.now() - 3_600_000;
  await db(env);
  const row = await env.DB.prepare("SELECT COUNT(*) AS n FROM hits WHERE ip_hash = ? AND ts > ?")
    .bind(ipHash, hourAgo).first();
  if ((row?.n ?? 0) >= RATE_LIMIT) return { ipHash, limited: true };
  await env.DB.prepare("INSERT INTO hits (ip_hash, ts) VALUES (?, ?)").bind(ipHash, Date.now()).run();
  return { ipHash, limited: false };
}

async function acceptReport(request, env, ctx) {
  const length = Number(request.headers.get("content-length") || "0");
  if (length > MAX_BODY) return json({ error: "report too large" }, 413);

  const raw = await request.text();
  if (raw.length > MAX_BODY) return json({ error: "report too large" }, 413);

  let body;
  try {
    body = JSON.parse(raw);
  } catch {
    return json({ error: "not json" }, 400);
  }

  const description = text(body.description, 4000).trim();
  if (description.length < 8) return json({ error: "description is too short" }, 400);

  const version = text(body.version, 40);
  if (!/^\d+\.\d+\.\d+/.test(version)) return json({ error: "version missing" }, 400);

  const log = text(body.log, MAX_TEXT);
  const diagnostics = text(body.diagnostics, MAX_TEXT);
  if (log.length + diagnostics.length > MAX_TEXT) return json({ error: "logs too large" }, 413);

  // The one optional field that can come back to the reporter. Empty is the normal
  // case and keeps the report anonymous.
  const contact = text(body.contact, 120).trim();

  const screenshot = typeof body.screenshot === "string" ? body.screenshot : "";
  if (screenshot.length > MAX_SHOT) return json({ error: "screenshot too large" }, 413);
  const shotType = screenshot.startsWith("/9j/") ? "jpeg" : screenshot.startsWith("iVBOR") ? "png" : "";
  if (screenshot && !shotType) return json({ error: "screenshot must be jpeg or png" }, 400);

  const { ipHash, limited } = await rateLimited(request, env);
  if (limited) return json({ error: "too many reports from this address - try again later" }, 429);

  const id = newId();
  let shotKey = null;
  if (screenshot) {
    const bytes = Uint8Array.from(atob(screenshot), (c) => c.charCodeAt(0));
    shotKey = `reports/${id}.${shotType}`;
    await env.FILES.put(shotKey, bytes, {
      httpMetadata: { contentType: shotType === "png" ? "image/png" : "image/jpeg" },
    });
  }

  await db(env);
  await env.DB.prepare(`INSERT INTO reports
      (id, created_at, status, description, version, stage, platform, gpu, settings, log, diagnostics, shot_key, shot_type, note, ip_hash, contact)
      VALUES (?, ?, 'new', ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, '', ?, ?)`)
    .bind(id, Date.now(), description, version, text(body.stage, 20), text(body.platform, 300),
      text(body.gpu, 400), text(body.settings, 8000), log, diagnostics, shotKey, shotType, ipHash, contact)
    .run();

  // The reply is the post's; the announcement must not hold it up.
  const ping = announce(env, { id, version, stage: text(body.stage, 20), gpu: text(body.gpu, 400), contact });
  if (ctx?.waitUntil) ctx.waitUntil(ping);
  else await ping;

  return json({ id }, 201);
}

async function listReports(request, env) {
  const url = new URL(request.url);
  const status = url.searchParams.get("status") || "";
  await db(env);
  const statement = STATUSES.has(status)
    ? env.DB.prepare(`SELECT id, created_at, status, version, stage, platform, gpu, substr(description, 1, 240) AS description,
        (shot_key IS NOT NULL) AS shot FROM reports WHERE status = ? ORDER BY created_at DESC LIMIT 200`).bind(status)
    : env.DB.prepare(`SELECT id, created_at, status, version, stage, platform, gpu, substr(description, 1, 240) AS description,
        (shot_key IS NOT NULL) AS shot FROM reports ORDER BY created_at DESC LIMIT 200`);
  const { results } = await statement.all();
  const counts = await env.DB.prepare("SELECT status, COUNT(*) AS n FROM reports GROUP BY status").all();
  return json({ reports: results ?? [], counts: counts.results ?? [] });
}

async function readReport(env, id) {
  await db(env);
  return env.DB.prepare("SELECT * FROM reports WHERE id = ?").bind(id).first();
}

export default {
  async fetch(request, env, ctx) {
    const url = new URL(request.url);
    const path = url.pathname;

    try {
      if (path === "/api/report" && request.method === "POST") {
        return await acceptReport(request, env, ctx);
      }

      if (path === "/api/session") {
        return json({ signedIn: await isAdmin(request, env), configured: Boolean((env.ADMIN_TOKEN || "").trim()) });
      }

      if (path === "/api/login" && request.method === "POST") {
        const token = (env.ADMIN_TOKEN || "").trim();
        let supplied = "";
        try {
          supplied = String((await request.json()).token || "").trim();
        } catch {
          return json({ error: "not json" }, 400);
        }
        if (!token) return json({ error: "no admin token is set for this deployment" }, 503);
        if (!supplied || !equal(await digest(supplied), await digest(token))) {
          return json({ error: "wrong token" }, 401);
        }
        const value = await hmac(token, "savitar-reports-admin-v1");
        return json({ signedIn: true }, 200, {
          "set-cookie": `${COOKIE}=${value}; HttpOnly; Secure; SameSite=Strict; Path=/; Max-Age=${SESSION_DAYS * 86400}`,
        });
      }

      if (path === "/api/logout" && request.method === "POST") {
        return json({ signedIn: false }, 200, {
          "set-cookie": `${COOKIE}=; HttpOnly; Secure; SameSite=Strict; Path=/; Max-Age=0`,
        });
      }

      if (path.startsWith("/api/reports")) {
        if (!(await isAdmin(request, env))) return json({ error: "not signed in" }, 401);
        if (request.method !== "GET" && request.method !== "PATCH") return json({ error: "method" }, 405);
        if (request.method === "PATCH" && !sameOrigin(request)) return json({ error: "cross-origin" }, 403);

        if (path === "/api/reports" && request.method === "GET") {
          return await listReports(request, env);
        }

        const match = path.match(/^\/api\/reports\/([0-9a-f]{16})(\/screenshot)?$/);
        if (!match) return json({ error: "not found" }, 404);
        const id = match[1];

        if (match[2] === "/screenshot" && request.method === "GET") {
          const row = await readReport(env, id);
          if (!row?.shot_key) return json({ error: "no screenshot" }, 404);
          const object = await env.FILES.get(row.shot_key);
          if (!object) return json({ error: "no screenshot" }, 404);
          return new Response(object.body, {
            headers: {
              "content-type": row.shot_type === "png" ? "image/png" : "image/jpeg",
              "cache-control": "private, max-age=300",
            },
          });
        }

        if (request.method === "GET") {
          const row = await readReport(env, id);
          if (!row) return json({ error: "not found" }, 404);
          return json({ report: row });
        }

        let patch;
        try {
          patch = await request.json();
        } catch {
          return json({ error: "not json" }, 400);
        }
        const status = String(patch.status || "");
        if (!STATUSES.has(status)) return json({ error: "unknown status" }, 400);
        await db(env);
        await env.DB.prepare("UPDATE reports SET status = ?, note = ? WHERE id = ?")
          .bind(status, text(patch.note, 4000), id).run();
        return json({ ok: true });
      }

      return env.ASSETS.fetch(request);
    } catch (error) {
      return json({ error: "server error", detail: String(error).slice(0, 300) }, 500);
    }
  },
};
