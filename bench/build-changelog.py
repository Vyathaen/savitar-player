#!/usr/bin/env python3
"""Build `/changelog/` from the **public** release notes.

Only `docs/changelog/*.md` is published - one file per build that actually went out as BETA.
`docs/history/` is the private engineering log and never reaches the site: a dev build that
nobody published has no note here and no post there.

    uv run python bench/build-changelog.py
    uv run python bench/build-changelog.py --dry

Each note supplies its own version (the file name), date, stage, title and body. The files and
their sha256 are not written by hand: they are read from a kept checksum file for that version
(`SHA256SUMS.txt` at the root or in `site/files/`, plus `docs/releases/<version>-SHA256SUMS.txt`),
and the byte count from the note where it states one.

The pages are static: no build step beyond this script, no JavaScript.
"""

from __future__ import annotations

import argparse
import html
import re
import shutil
import sys
from pathlib import Path

from site_chrome import footer_html, header_html

ROOT = Path(__file__).resolve().parent.parent
NOTES = ROOT / "docs" / "changelog"
OUT = ROOT / "site" / "changelog"

MONTHS = ["January", "February", "March", "April", "May", "June", "July",
          "August", "September", "October", "November", "December"]

# The header and the footer come from `bench/site_chrome.py`, the same place the
# hand-written pages take theirs from, so a link added there reaches every page
# (2026-11-30: this file kept its own copy and `/changelog/` was the page that
# grew a different nav).
HEADER = header_html("changelog")
FOOTER = footer_html()


# ---------------------------------------------------------------- markdown

def esc(text: str) -> str:
    return html.escape(text, quote=False)


class Renderer:
    """The subset of Markdown the release notes use."""

    def __init__(self, slugs: set[str]) -> None:
        self.slugs = slugs

    def link_target(self, href: str) -> str | None:
        if href.startswith(("http://", "https://", "mailto:")):
            return href
        if href.startswith("/"):
            return href
        return None

    def inline(self, text: str) -> str:
        text = esc(text)
        codes: list[str] = []

        def keep(match: re.Match[str]) -> str:
            codes.append(match.group(1))
            return f"\x00{len(codes) - 1}\x00"

        text = re.sub(r"`([^`]+)`", keep, text)
        # Non-greedy: a bold opening sometimes carries an *emphasis* inside it.
        text = re.sub(r"\*\*(.+?)\*\*", r"<strong>\1</strong>", text)
        text = re.sub(r"(?<![\w*])[*_]([^*_\n]+)[*_](?![\w*])", r"<em>\1</em>", text)

        def link(match: re.Match[str]) -> str:
            label, href = match.group(1), match.group(2)
            target = self.link_target(href)
            if target is None:
                return label
            return f'<a href="{html.escape(target)}">{label}</a>'

        text = re.sub(r"\[([^\]]+)\]\(([^)\s]+)\)", link, text)
        text = re.sub(r"\x00(\d+)\x00", lambda m: f"<code>{codes[int(m.group(1))]}</code>", text)
        return text

    def table(self, rows: list[str]) -> str:
        cells = [[c.strip() for c in row.strip().strip("|").split("|")] for row in rows]
        if len(cells) > 1 and re.match(r"^[-: ]+$", "".join(cells[1])):
            head, body = cells[0], cells[2:]
        else:
            head, body = None, cells
        out = ['<table class="md-table">']
        if head:
            out.append("<thead><tr>" + "".join(f"<th>{self.inline(c)}</th>" for c in head) + "</tr></thead>")
        out.append("<tbody>")
        for row in body:
            out.append("<tr>" + "".join(f"<td>{self.inline(c)}</td>" for c in row) + "</tr>")
        out.append("</tbody></table>")
        return "".join(out)

    def render(self, markdown: str) -> str:
        if markdown.startswith("\ufeff"):
            markdown = markdown[1:]
        lines = markdown.replace("\r\n", "\n").replace("\r", "\n").split("\n")
        out: list[str] = []
        para: list[str] = []
        bullet: list[str] = []
        numbered: list[str] = []
        quote: list[str] = []

        def flush() -> None:
            if para:
                out.append("<p>" + self.inline(" ".join(x.strip() for x in para)) + "</p>")
                para.clear()
            if bullet:
                out.append("<ul>" + "".join(f"<li>{self.inline(x)}</li>" for x in bullet) + "</ul>")
                bullet.clear()
            if numbered:
                out.append("<ol>" + "".join(f"<li>{self.inline(x)}</li>" for x in numbered) + "</ol>")
                numbered.clear()
            if quote:
                out.append("<blockquote>" + self.inline(" ".join(quote)) + "</blockquote>")
                quote.clear()

        i = 0
        while i < len(lines):
            line = lines[i].strip()
            if not line:
                flush()
                i += 1
                continue
            if line.startswith("```"):
                flush()
                block = []
                i += 1
                while i < len(lines) and not lines[i].strip().startswith("```"):
                    block.append(lines[i].rstrip())
                    i += 1
                i += 1
                out.append("<pre><code>" + esc("\n".join(block)) + "</code></pre>")
                continue
            if re.match(r"^(Date|Stage):", line):
                i += 1
                continue
            if line.startswith("#"):
                level = len(line) - len(line.lstrip("#"))
                if level == 1:
                    i += 1
                    continue
                flush()
                tag = "h2" if level == 2 else "h3"
                out.append(f"<{tag}>{self.inline(line.lstrip('#').strip())}</{tag}>")
                i += 1
                continue
            if line.startswith("|"):
                flush()
                rows = []
                while i < len(lines) and lines[i].strip().startswith("|"):
                    rows.append(lines[i])
                    i += 1
                out.append(self.table(rows))
                continue
            if line.startswith(">"):
                quote.append(line.lstrip("> ").strip())
                i += 1
                continue
            if re.match(r"^[-*] ", line):
                bullet.append(line[2:].strip())
                i += 1
                while i < len(lines) and lines[i].startswith(("  ", "\t")) and lines[i].strip():
                    bullet[-1] += " " + lines[i].strip()
                    i += 1
                continue
            if re.match(r"^\d+\. ", line):
                numbered.append(re.sub(r"^\d+\.\s*", "", line))
                i += 1
                while i < len(lines) and lines[i].startswith(("  ", "\t")) and lines[i].strip():
                    numbered[-1] += " " + lines[i].strip()
                    i += 1
                continue
            para.append(line)
            i += 1
        flush()
        return "\n".join(out)


# ---------------------------------------------------------------- the data

def dated(iso: str) -> str:
    match = re.match(r"^(\d{4})-(\d{2})-(\d{2})$", iso)
    if not match:
        return iso
    year, month, day = (int(x) for x in match.groups())
    return f"{day} {MONTHS[month - 1]} {year}"


def short_date(iso: str) -> str:
    match = re.match(r"^(\d{4})-(\d{2})-(\d{2})$", iso)
    if not match:
        return iso
    year, month, day = (int(x) for x in match.groups())
    return f"{day} {MONTHS[month - 1][:3]} {year}"


def version_key(version: str) -> tuple:
    return tuple(int(x) for x in re.findall(r"\d+", version))


def read_notes() -> list[dict]:
    """One public note per build that went out, newest first."""
    notes: list[dict] = []
    for path in sorted(NOTES.glob("*.md")):
        if path.name.lower() == "readme.md":
            continue
        text = path.read_text(encoding="utf-8-sig").replace("\r\n", "\n")
        date = stage = ""
        title = ""
        for line in text.split("\n")[:10]:
            stripped = line.strip()
            if stripped.startswith("# ") and not title:
                title = stripped[2:].strip()
                title = re.sub(rf"^{re.escape(path.stem)}\s*[-–—:]\s*", "", title).strip()
            match = re.match(r"^Date:\s*(\d{4}-\d{2}-\d{2})", stripped)
            if match:
                date = match.group(1)
            match = re.match(r"^Stage:\s*([A-Za-z]+)", stripped)
            if match:
                stage = match.group(1).upper()
        if not date:
            raise SystemExit(f"docs/changelog/{path.name}: needs a `Date: YYYY-MM-DD` line")
        notes.append({
            "version": path.stem,
            "slug": path.stem,
            "date": date,
            "stage": stage or "BETA",
            "title": title or f"Savitar Player {path.stem}",
            "file": path,
        })
    notes.sort(key=lambda n: (n["date"], version_key(n["version"])), reverse=True)
    return notes


def checksums() -> dict[str, str]:
    """Every sha256 this project kept, keyed by file name."""
    found: dict[str, str] = {}
    candidates = [ROOT / "SHA256SUMS.txt", ROOT / "site" / "files" / "SHA256SUMS.txt"]
    release_dir = ROOT / "docs" / "releases"
    if release_dir.is_dir():
        candidates += sorted(release_dir.glob("*.txt"))
    for path in candidates:
        if not path.exists():
            continue
        for line in path.read_text(encoding="utf-8").splitlines():
            parts = line.split()
            if len(parts) >= 2 and re.match(r"^[0-9a-fA-F]{64}$", parts[0]):
                found[parts[-1].lstrip("*")] = parts[0].lower()
    return found


def release_files(note_text: str, version: str, sums: dict[str, str]) -> list[dict]:
    """The setup and the zip for one version, with the bytes and hash we know."""
    files: list[dict] = []
    for suffix, label in (("setup.exe", "Installer"), ("win-x64.zip", "Zip")):
        name = f"SavitarPlayer-{version}-{suffix}"
        size = None
        match = re.search(re.escape(name) + r"`?[^\n]{0,40}?\(([\d,]+)\s*B", note_text)
        if match:
            size = int(match.group(1).replace(",", ""))
        sha = sums.get(name)
        if not size and not sha:
            continue
        files.append({
            "label": label,
            "name": name,
            "bytes": size,
            "size": f"{size / 1048576:.0f} MB" if size else "",
            "sha256": sha,
        })
    return files


# ---------------------------------------------------------------- the pages

def head(title: str, description: str) -> str:
    return f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{esc(title)}</title>
<meta name="description" content="{esc(description)}">
<meta name="color-scheme" content="dark">
<meta name="theme-color" content="#08070b">
<link rel="icon" href="/assets/favicon.ico" sizes="any">
<link rel="stylesheet" href="/styles.css">
</head>
<body>

{HEADER}
"""


def files_block(files: list[dict]) -> str:
    if not files:
        return ""
    hashed = any(f["sha256"] for f in files)
    rows = []
    for f in files:
        hash_cell = (f'<code class="hash">{f["sha256"]}</code>' if f["sha256"]
                     else '<span class="none">sha256 not archived</span>')
        rows.append(
            "<tr>"
            f'<th scope="row">{esc(f["label"])}</th>'
            f'<td><span class="name">{esc(f["name"])}</span></td>'
            f'<td class="num">{esc(f["size"])}</td>'
            f"<td>{hash_cell}</td>"
            "</tr>"
        )
    note = ""
    if not hashed:
        note = ('<p class="note">This build has been replaced, and only the current build\'s '
                'checksums are kept. The download page has the ones that count.</p>')
    return f"""
      <section class="release-files">
        <h2>Files</h2>
        <div class="table-wrap">
          <table class="hashes">
            <thead><tr><th>Build</th><th>File</th><th>Size</th><th>SHA-256</th></tr></thead>
            <tbody>{''.join(rows)}</tbody>
          </table>
        </div>
        {note}
      </section>"""


def post_page(release: dict, html_body: str, files: list[dict], newer: dict | None,
              older: dict | None, count: int, latest: str) -> str:
    pager = ['<nav class="pager">']
    if newer:
        pager.append(f'<a href="/changelog/{newer["slug"]}/">&larr; {esc(newer["version"])}</a>')
    else:
        pager.append('<a href="/changelog/">&larr; Every release</a>')
    if older:
        pager.append(f'<a href="/changelog/{older["slug"]}/">{esc(older["version"])} &rarr;</a>')
    elif newer:
        pager.append('<a href="/changelog/">Every release</a>')
    pager.append("</nav>")

    return head(
        f"Savitar Player {release['version']} — {release['title']}",
        f"Release notes for Savitar Player {release['version']}, {dated(release['date'])}.",
    ) + f"""
<main>

  <section class="page-head post-head">
    <div class="wrap">
      <span class="eyebrow">{esc(release['stage'])} · {esc(dated(release['date']))}</span>
      <h1>{esc(release['version'])}</h1>
      <p class="post-title">{esc(release['title'])}</p>
      <p class="post-meta">
        <span>{count} public {('release' if count == 1 else 'releases')}</span>
        <span>Current build <a href="/download/">{esc(latest)}</a></span>
      </p>
    </div>
  </section>

  <section>
    <div class="wrap">
      <article class="prose post">
{html_body}
      </article>
{files_block(files)}
      {''.join(pager)}
    </div>
  </section>

</main>

{FOOTER}

</body>
</html>
"""


def index_page(releases: list[dict], latest: str) -> str:
    rows = []
    for r in releases:
        full = r["title"].replace("`", "")
        shown = full if len(full) <= 150 else full[:149].rstrip() + "…"
        rows.append(
            f'<a class="rel" href="/changelog/{r["slug"]}/" title="{esc(full)}">'
            f'<span class="date">{esc(short_date(r["date"]))}</span>'
            f'<span class="ver">{esc(r["version"])}</span>'
            f'<span class="stage">{esc(r["stage"])}</span>'
            f'<span class="title">{esc(shown)}</span>'
            '<span class="go">&rarr;</span>'
            "</a>"
        )

    body = (f"""
      <div class="rel-list">
        {''.join(rows)}
      </div>""" if rows else """
      <p class="note">No public build has been released yet.</p>""")

    intro = ("Every build that has gone out to the public, newest first, with its date, what changed "
             "and the files it shipped." if rows else
             "This page lists the public builds. Nothing has been published yet.")
    if rows:
        intro += f" The current build is <a href=\"/download/\">{esc(latest)}</a>."

    return head(
        "Changelog — every public Savitar Player build",
        "Every public Savitar Player release, newest first, with the date, what changed and the files it shipped.",
    ) + f"""
<main>

  <section class="page-head">
    <div class="wrap">
      <span class="eyebrow">Beta · newest first</span>
      <h1>Changelog</h1>
      <p>{intro}</p>
    </div>
  </section>

  <section class="rel-section">
    <div class="wrap">{body}
    </div>
  </section>

</main>

{FOOTER}

</body>
</html>
"""


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dry", action="store_true", help="count the pages, write nothing")
    args = parser.parse_args()

    if not NOTES.is_dir():
        print("no docs/changelog/ - nothing public to publish", file=sys.stderr)
        return 1

    releases = read_notes()
    latest = releases[0]["version"] if releases else ""
    renderer = Renderer({r["slug"] for r in releases})
    sums = checksums()

    pages: list[tuple[Path, str]] = []
    for position, release in enumerate(releases):
        text = release["file"].read_text(encoding="utf-8-sig")
        body = renderer.render(text)
        files = release_files(text, release["version"], sums)
        newer = releases[position - 1] if position > 0 else None
        older = releases[position + 1] if position + 1 < len(releases) else None
        pages.append((
            OUT / release["slug"] / "index.html",
            post_page(release, body, files, newer, older, len(releases), latest),
        ))
    pages.append((OUT / "index.html", index_page(releases, latest)))

    if args.dry:
        print(f"{len(releases)} public posts + 1 index would be written to {OUT.relative_to(ROOT)}")
        return 0

    if OUT.exists():
        shutil.rmtree(OUT)
    for path, content in pages:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8", newline="\n")
    print(f"wrote {len(releases)} public posts and 1 index to {OUT.relative_to(ROOT)}")
    if releases:
        print(f"latest public build: {releases[0]['stage']} {latest}")
    else:
        print("nothing published yet - the index says so")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
