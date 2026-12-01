# Public release notes

These are the notes the public reads, and the only release text that leaves this project: the
site's `/changelog/`, the `#changelog` channel and anything else public. `docs/history/` is the
private engineering log and is never published.

- **One file per public build**, named for its version: `0.60.83.md`.
- **The version is the file name.** A public build keeps the version its dev build carried - the
  numbering is one sequence, so `BETA 0.60.83` is the same tree that read `DEV 0.60.83` yesterday.
- **The file is a draft until the owner approves it** (2026-12-01). It is written first and shown to him as the exact text that will go out; `bench/build-changelog.py`, `bench/discord-release.py`, a GitHub release and any other carrier wait for his yes, and the text he approved is what publishes - not a later edit of it.
- **A dev build that is never published gets no file here.** Most do not. If it is only for the
  tree, it belongs in `docs/history/` and nowhere else.
- **Write for someone using the player**, not for the maintainer: what changed for them and what they have to do, at the length and in the voice of another app's patch notes (owner, 2026-12-01). No benchmark tables, medians, cue counts, percentages or "we measured" figures - a number earns its place only when a person acts on it ("about six minutes on a three-hour film"), never when it shows the work. No test films, file names or sample lines from them, no log lines, class names, settings keys or crash-dump paths, no internal names for builds or scripts, no account of how a change was verified, and nothing that repeats what the owner said in a report or a chat. Everything technical belongs in `docs/history/` and `docs/benchmarks/`, which are never published.

## The file

```markdown
# 0.60.83 - The community buttons reach somewhere

Date: 2026-11-30
Stage: BETA

**The opening sentence, in bold, saying what this build is about.** Then the detail.

## What changed

- One line a user can act on.
```

`Date:` and `Stage:` are required; the H1 minus the version is the title, and the rest is rendered
as the post body (`##` headings, bullets, numbered lists, quotes, tables, fenced code).

The files and their hashes are not written by hand: the page reads them from `SHA256SUMS.txt` (and
`docs/releases/<version>-SHA256SUMS.txt` if a round keeps one), which is why a round that publishes
must leave its checksums behind for the note to have them.
