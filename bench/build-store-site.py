#!/usr/bin/env python3
"""Build the published contract pages from docs/store/.

Three buyer-facing documents, three dated paths, one stylesheet, no JavaScript:

  site/terms/<version>/index.html          Part A, the product page
  site/withdrawal/<version>/index.html     withdrawal/2026-11-29-v1.md
  site/requirements/<version>/index.html   Part C, the requirements statement
  site/archive/index.html                  every published version
  site/index.html                          redirect to the archive
  site/styles.css

The Markdown in docs/store/ is the canonical text, and a published path must serve
it unchanged. So this script does only what the README's "Exact steps" says:
fill the four URL tokens from --origin, refuse to write if any other named token
would reach a page, drop each file's title block and HTML comments (the page
supplies a title header and a version footer), unwrap the hard line breaks, and
render a Markdown subset.

    uv run python bench/build-store-site.py --origin https://savitar.example
    uv run python bench/build-store-site.py --origin https://savitar.example --out /tmp/site

Exit status is 1 when a named token would be published; nothing is written then.
"""

from __future__ import annotations

import argparse
import html
import posixpath
import re
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
STORE = REPO / "docs" / "store"

# The four tokens whose value is the origin.
URL_TOKENS = ("URL", "ARCHIVE URL", "WITHDRAWAL URL", "REQUIREMENTS URL")

TITLES = {
    "terms": "Savitar Player",
    "withdrawal": "Withdrawing from a purchase",
    "requirements": "What your PC needs",
}

STYLES = """\
:root { color-scheme: light dark; }
body {
  margin: 0 auto; padding: 2.5rem 1.25rem 4rem; max-width: 46rem;
  font: 16px/1.65 "Segoe UI", system-ui, sans-serif;
  background: #fff; color: #1b1b1f;
}
header { border-bottom: 1px solid #d8d8dd; margin-bottom: 2rem; padding-bottom: .75rem; }
header p { margin: .25rem 0 0; color: #5c5c66; font-size: .9rem; }
h1 { font-size: 1.85rem; line-height: 1.2; margin: 0 0 .35rem; }
h2 { font-size: 1.3rem; margin: 2.25rem 0 .75rem; }
h3 { font-size: 1.05rem; margin: 1.75rem 0 .5rem; }
h4 { font-size: 1rem; margin: 1.5rem 0 .4rem; }
p, li { margin: .6rem 0; }
ul { padding-left: 1.35rem; }
blockquote {
  margin: 1.1rem 0; padding: .1rem 1rem; border-left: 3px solid #b9b9c4;
  background: #f6f6f8; color: #31313a;
}
table { border-collapse: collapse; margin: 1.1rem 0; width: 100%; font-size: .95rem; }
th, td { border: 1px solid #d8d8dd; padding: .45rem .6rem; text-align: left; vertical-align: top; }
th { background: #f2f2f5; }
code { font: .92em Consolas, monospace; background: #f2f2f5; padding: .1rem .25rem; }
pre { overflow-x: auto; background: #f6f6f8; border-left: 3px solid #b9b9c4; padding: .75rem 1rem;
  margin: 1.1rem 0; font: .9rem/1.55 Consolas, monospace; }
pre code { background: none; padding: 0; }
hr { border: 0; border-top: 1px solid #d8d8dd; margin: 2rem 0; }
footer { margin-top: 3rem; border-top: 1px solid #d8d8dd; padding-top: .75rem;
  color: #5c5c66; font-size: .9rem; }
a { color: #1652b8; }
@media (prefers-color-scheme: dark) {
  body { background: #16161a; color: #e9e9ee; }
  header, hr, footer, th, td { border-color: #35353d; }
  header p, footer { color: #a5a5b2; }
  blockquote { background: #1e1e24; color: #d8d8e0; border-color: #4a4a57; }
  th, code, pre { background: #23232b; }
  pre { border-color: #4a4a57; }
  a { color: #8ab4f8; }
}
"""


def strip_comments(text: str) -> str:
    return re.sub(r"<!--.*?-->", "", text, flags=re.S)


def after_title_block(text: str) -> str:
    """Drop the file's H1 and the publication lead above the first heading.

    Both are notes about the file - where it is published, which part of which
    version it is - and the page supplies that in its header and footer. Every
    word below the first heading is the buyer's text and is kept verbatim.
    """
    for match in re.finditer(r"^#{1,4} ", text, flags=re.M):
        return text[match.start():]
    return text


def split_parts(text: str) -> tuple[str, dict[str, str]]:
    """Front matter (before Part A) and the four parts, keyed by letter."""
    marks = list(re.finditer(r"^## Part ([A-D]) — .*$", text, flags=re.M))
    if not marks:
        raise SystemExit("split_parts: no '## Part X — ...' headings found")
    front = text[: marks[0].start()]
    parts: dict[str, str] = {}
    for index, mark in enumerate(marks):
        end = marks[index + 1].start() if index + 1 < len(marks) else len(text)
        parts[mark.group(1)] = text[mark.end():end]
    return front, parts


def named_tokens(front: str) -> list[str]:
    """Every token the Placeholders table names, in table order."""
    tokens: list[str] = []
    for line in front.splitlines():
        match = re.match(r"^\|\s*`(\[[^`]+\])`\s*\|", line)
        if match and match.group(1)[1:-1] not in tokens:
            tokens.append(match.group(1)[1:-1])
    if not tokens:
        raise SystemExit("named_tokens: the Placeholders table named no tokens")
    return tokens


def relative_href(url: str, origin: str, depth: int) -> str:
    if origin and url.startswith(origin + "/"):
        rest = url[len(origin) + 1:].rstrip("/")
        return posixpath.relpath(rest or ".", "../" * depth) + "/"
    return url


def inline(text: str, origin: str, depth: int) -> str:
    """Code, links, bold and italic, on HTML-escaped text."""
    codes: list[str] = []

    def keep_code(match: re.Match[str]) -> str:
        codes.append(f"<code>{html.escape(match.group(1))}</code>")
        return f"\x00{len(codes) - 1}\x00"

    text = re.sub(r"`([^`]+)`", keep_code, text)
    text = html.escape(text, quote=False)
    text = re.sub(
        r"\[([^\]]+)\]\(([^)\s]+)\)",
        lambda m: '<a href="%s">%s</a>' % (
            html.escape(relative_href(m.group(2), origin, depth)), m.group(1)),
        text)
    text = re.sub(r"\*\*([^*]+)\*\*", r"<strong>\1</strong>", text)
    text = re.sub(r"(?<![\w*])\*([^*\n]+)\*(?![\w*])", r"<em>\1</em>", text)
    return re.sub(r"\x00(\d+)\x00", lambda m: codes[int(m.group(1))], text)


CODE_LINE = re.compile(r"^@@CODE(\d+)@@$")
FENCE = re.compile(r"^(>\s*)?```[a-zA-Z]*\s*$")


def extract_fences(text: str) -> tuple[str, list[str]]:
    """Pull fenced blocks out, leaving a @@CODEn@@ line where each one was.

    The Annex I(B) form is a fenced block, and it sits inside a quotation, so a
    placeholder keeps its `>` prefix and comes back out as a preformatted block
    in the same place.
    """
    lines = text.splitlines()
    kept: list[str] = []
    codes: list[str] = []
    index = 0
    while index < len(lines):
        match = FENCE.match(lines[index].strip())
        if not match:
            kept.append(lines[index])
            index += 1
            continue
        prefix = "> " if match.group(1) else ""
        block: list[str] = []
        index += 1
        while index < len(lines) and not FENCE.match(lines[index].strip()):
            block.append(re.sub(r"^>\s?", "", lines[index]))
            index += 1
        index += 1
        kept.append(f"{prefix}@@CODE{len(codes)}@@")
        codes.append("\n".join(block))
    return "\n".join(kept), codes


def blocks(text: str):
    """(kind, payload) for headings, tables, lists, quotes, rules and paragraphs.

    This is also where hard-wrapped lines are unwrapped, so a token split across
    two lines - the footer's `[ARCHIVE` / `URL]` - is seen as one token.
    """
    lines = text.splitlines()
    index = 0
    while index < len(lines):
        stripped = lines[index].strip()
        if not stripped:
            index += 1
            continue

        if re.match(r"^#{1,4} ", stripped):
            hashes, _, title = stripped.partition(" ")
            yield "heading", (len(hashes), title)
            index += 1
            continue

        if stripped == "---":
            yield "rule", None
            index += 1
            continue

        if stripped.startswith("|"):
            rows = []
            while index < len(lines) and lines[index].strip().startswith("|"):
                rows.append(lines[index].strip())
                index += 1
            yield "table", rows
            continue

        if stripped.startswith("- "):
            items: list[list[str]] = []
            while index < len(lines):
                current = lines[index].strip()
                if current.startswith("- "):
                    items.append([current[2:]])
                elif current and not current.startswith(("|", "#", ">", "---")):
                    items[-1].append(current)
                else:
                    break
                index += 1
            yield "list", [" ".join(item) for item in items]
            continue

        if stripped.startswith(">"):
            quoted: list[tuple[str, object]] = []
            paragraph: list[str] = []
            while index < len(lines) and lines[index].strip().startswith(">"):
                inner = lines[index].strip().lstrip(">").strip()
                code = CODE_LINE.match(inner)
                if code:
                    if paragraph:
                        quoted.append(("text", " ".join(paragraph)))
                        paragraph = []
                    quoted.append(("code", int(code.group(1))))
                elif not inner:
                    if paragraph:
                        quoted.append(("text", " ".join(paragraph)))
                        paragraph = []
                else:
                    paragraph.append(inner)
                index += 1
            if paragraph:
                quoted.append(("text", " ".join(paragraph)))
            yield "quote", quoted
            continue

        paragraph = []
        while index < len(lines):
            current = lines[index].strip()
            if not current or current.startswith(("|", "#", ">", "- ", "---")):
                break
            paragraph.append(current)
            index += 1
        yield "paragraph", " ".join(paragraph)


def render(body: str, origin: str, depth: int, fill) -> str:
    body, codes = extract_fences(body)
    out: list[str] = []
    for kind, payload in blocks(body):
        if kind == "heading":
            level, title = payload
            out.append(f"<h{level}>{inline(fill(title), origin, depth)}</h{level}>")
        elif kind == "rule":
            out.append("<hr>")
        elif kind == "table":
            out.append(render_table(payload, origin, depth, fill))
        elif kind == "list":
            items = "".join(f"<li>{inline(fill(i), origin, depth)}</li>" for i in payload)
            out.append(f"<ul>{items}</ul>")
        elif kind == "quote":
            parts = []
            for kind_, value in payload:
                if kind_ == "code":
                    parts.append(f"<pre><code>{html.escape(fill(codes[value]))}</code></pre>")
                else:
                    parts.append(f"<p>{inline(fill(value), origin, depth)}</p>")
            out.append("<blockquote>" + "".join(parts) + "</blockquote>")
        else:
            code = CODE_LINE.match(payload)
            if code:
                out.append(f"<pre><code>{html.escape(fill(codes[int(code.group(1))]))}</code></pre>")
            else:
                out.append(f"<p>{inline(fill(payload), origin, depth)}</p>")
    while out and out[-1] == "<hr>":
        out.pop()
    return "\n".join(out)


def render_table(rows: list[str], origin: str, depth: int, fill) -> str:
    def cells(row: str) -> list[str]:
        return [cell.strip() for cell in row.strip().strip("|").split("|")]

    header = cells(rows[0])
    body = [cells(row) for row in rows[1:] if not re.match(r"^\|[\s:\-|]+\|?$", row)]
    head = "".join(f"<th>{inline(fill(c), origin, depth)}</th>" for c in header)
    out = [f"<table><thead><tr>{head}</tr></thead><tbody>"]
    for row in body:
        out.append("<tr>" + "".join(f"<td>{inline(fill(c), origin, depth)}</td>"
                                    for c in row) + "</tr>")
    out.append("</tbody></table>")
    return "".join(out)


def page(title: str, version: str, date: str, body: str, depth: int,
         styles: str, footer: str = "") -> str:
    return f"""<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{html.escape(title)} — Savitar Player</title>
<link rel="stylesheet" href="{styles}">
</head>
<body>
<header>
<h1>{html.escape(title)}</h1>
<p>Savitar Player Export licence &middot; version {html.escape(version)}, dated {html.escape(date)}</p>
</header>
<main>
{body}
{footer}</main>
</body>
</html>
"""


def version_rows(readme: str) -> list[tuple[str, str, str]]:
    """(label, date, version) from the README version table."""
    rows = []
    for line in readme.splitlines():
        match = re.match(r"^\|\s*(\d+)\s*\|\s*(\d{4}-\d{2}-\d{2})\s*\|\s*`([^`]+)\.md`", line)
        if match:
            rows.append((match.group(1), match.group(2), match.group(3)))
    return rows


def build(origin: str, version: str, out: Path, store: Path) -> list[Path]:
    consolidated = store / f"{version}.md"
    withdrawal_md = store / "withdrawal" / f"{version}.md"
    for path in (consolidated, withdrawal_md):
        if not path.exists():
            raise SystemExit(f"{path} does not exist")

    date = version.split("-v")[0]
    front, parts = split_parts(strip_comments(consolidated.read_text(encoding="utf-8")))
    tokens = named_tokens(front)

    addresses = {
        "URL": f"{origin}/terms/{version}/",
        "WITHDRAWAL URL": f"{origin}/withdrawal/{version}/",
        "REQUIREMENTS URL": f"{origin}/requirements/{version}/",
        "ARCHIVE URL": f"{origin}/archive/",
    }

    def fill(text: str) -> str:
        for name in URL_TOKENS:
            text = text.replace(f"[{name}]", addresses[name])
        return text

    documents = {
        "terms": after_title_block(parts["A"]),
        "withdrawal": after_title_block(
            strip_comments(withdrawal_md.read_text(encoding="utf-8"))),
        # The requirements page is the buyer's statement. The section below it
        # addresses the seller - "the line the checkout must carry" - and is
        # quoted in Part D and the README instead of published as an instruction.
        "requirements": after_title_block(parts["C"]).split(
            "### The line the seller's checkout must carry")[0].rstrip(),
    }

    rendered = {name: render(text, origin, 2, fill) for name, text in documents.items()}

    # A token that would still be published stops the build. Checked on the
    # rendered pages, which is where a token split across lines would surface.
    leftover = sorted({f"[{name}]" for name in tokens if name not in URL_TOKENS
                       for markup in rendered.values() if f"[{name}]" in markup})
    # A bracketed price is the price table's own version of an unfilled token:
    # item 3 of the README list, filled from the seller's list, never published
    # as a guess either side can be charged against.
    leftover += sorted(set(re.findall(r"\[(?:€|PLN|US\$)\s?[\d.,]+\]",
                                      " ".join(rendered.values()))))
    leftover = sorted(set(leftover))
    if leftover:
        print("refusing to write: these named tokens would be published:", file=sys.stderr)
        for token in leftover:
            print(f"  {token}", file=sys.stderr)
        print("see docs/store/README.md, 'Go-live status: what still blocks publication'",
              file=sys.stderr)
        print("a bracketed price means the price table still holds placeholders",
              file=sys.stderr)
        raise SystemExit(1)

    out.mkdir(parents=True, exist_ok=True)
    (out / "styles.css").write_text(STYLES, encoding="utf-8", newline="\n")

    label = version.split("-v")[-1] if "-v" in version else "1"

    written: list[Path] = []
    for name, body in rendered.items():
        target = out / name / version / "index.html"
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(
            page(TITLES[name], label, date, body, 2, "../../styles.css"),
            encoding="utf-8", newline="\n")
        written.append(target)

    rows = version_rows((store / "README.md").read_text(encoding="utf-8"))
    if not rows:
        rows = [("1", date, version)]
    entries = []
    for label, row_date, row_version in rows:
        links = ", ".join(
            f'<a href="../{name}/{row_version}/">{TITLES[name]}</a>'
            for name in ("terms", "withdrawal", "requirements"))
        entries.append(f"<li>Version {label} &mdash; {row_date}: {links}</li>")
    archive_target = out / "archive" / "index.html"
    archive_target.parent.mkdir(parents=True, exist_ok=True)
    archive_target.write_text(
        page("Contract versions", label, date,
             "<p>Every version of the product page, the withdrawal information and the "
             "requirements statement published for the Savitar Player Export licence. "
             "The version in force when you bought is the one that forms part of your "
             "contract, and it stays readable here.</p>\n<ul>\n" + "\n".join(entries)
             + "\n</ul>",
             1, "../styles.css"),
        encoding="utf-8", newline="\n")
    written.append(archive_target)

    root = out / "index.html"
    root.write_text(
        '<!DOCTYPE html>\n<html lang="en">\n<head>\n<meta charset="utf-8">\n'
        '<meta http-equiv="refresh" content="0; url=archive/">\n'
        "<title>Savitar Player — contract versions</title>\n</head>\n<body>\n"
        '<p><a href="archive/">Contract versions</a></p>\n</body>\n</html>\n',
        encoding="utf-8", newline="\n")
    written.append(root)
    return written


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--origin", required=True,
                        help="public origin the pages live at, e.g. https://savitar.example")
    parser.add_argument("--version", help="dated version, default the newest in docs/store")
    parser.add_argument("--out", default=str(REPO / "site"),
                        help="output folder (default: site/ in the repository root)")
    parser.add_argument("--store", default=str(STORE),
                        help="folder to read the dated files from (default docs/store); "
                             "point it at a scratch copy for a dry run")
    args = parser.parse_args()
    store = Path(args.store)

    origin = args.origin.rstrip("/")
    if not re.match(r"^https?://[^/\s]+$", origin):
        raise SystemExit("--origin must be scheme://host with no path, e.g. https://savitar.example")

    version = args.version
    if not version:
        found = sorted(path.stem for path in store.glob("*-v*.md"))
        if not found:
            raise SystemExit("no dated version file in docs/store")
        version = found[-1]

    written = build(origin, version, Path(args.out), store)
    for path in written:
        print(f"wrote {path} ({path.stat().st_size} B)")
    print(f"ok: version {version} at {origin}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
