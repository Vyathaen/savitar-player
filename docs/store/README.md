# Store copy: the dated versions of what a buyer was told

**Status: deferred, 2026-11-29.** Nothing is sold. The player is free and every
feature is open, Export included, with no key (release plan, section 1). This
folder keeps the store work - the contract copy, the blocker list, the builder -
as the template for the **Savitar Server**, the only paid product left in the
plan, and it goes live again the day that ships. Version 1 sold the Export
licence at €9.19; it was never live and no sale was made under it, so its text is
corrected in place rather than re-versioned.

**The page that ships with the free player (0.60.82) is `2026-11-29-download.md`.**
It replaces the product page for a build that sells nothing: what the player is,
the installer and the zip with their sizes and SHA-256, the requirements, the
unsigned/SmartScreen warning and the Ko-fi link. It carries none of the Article
6(1) furniture, because there is no contract - no price, no seller, no withdrawal
right, no conformity guarantee. The withdrawal page and Part C do not apply to
this build either: a free copy has nothing to withdraw from and no purchase whose
conformity could fail. Both are **retired, not deleted**, and stay as the skeleton
the Server's own pages will be cut from.

**Licence citations.** The pages cite `LICENSE.txt` sections — §3b (who the
seller is), §3c (withdrawal), §8a and §8d (the guarantee and what is not
promised). Those are citations to **licence v3**; v5 (2026-11-29) is the free
text, names the Savitar Server as the paid product, and no longer has them. They must be re-pointed against the version that
ships with the Server before any of these pages is published, not carried over
as they stand.

## Go-live status: what still blocks publication

**The copy is done.** All six pre-contract items are in the files — tax-inclusive
per-market price with the charge currency, the Annex I(B) form, the telephone
number, the complaints policy with its ADR line, the requirements stated on the
page, and guarantee wording that matches §8a instead of promising two years
unconditionally. Do not re-open those; check this list instead. The two places a
Server re-cut has to change are the price table (the Server's own, not €9.19) and
Part C's Export-specific requirement; everything else - seller split, withdrawal,
guarantee ladder, complaints, ADR, hosting and permanence - carries over
unchanged.

Nothing below is editing work on the text. Each line is an answer or an address
that does not exist yet.

| # | blocker | who supplies it | unblocks |
| -- | -- | -- | -- |
| 1 | `[MOR LEGAL NAME]`, `[MOR ADDRESS]`, `[MOR REGISTRATION]`, `[MOR VAT ID]`, `[MOR PHONE]`, `[MOR SUPPORT EMAIL]` | merchant of record | naming the seller, the telephone Art 6(1)(c) requires, and every withdrawal and complaint route |
| 2 | `[charge currency]` | merchant of record | the currency the charge is actually made in |
| 3 | the per-market price list, VAT included | merchant of record | the price table; the checkout's total governs, so ours must match it to the cent |
| 4 | the ADR answer — the body the seller is subject to, or a statement there is none | merchant of record | Art 6(1)(t), in the page's Complaints section and Part B |
| 5 | the complaints windows (`[5]` acknowledgement, `[15]` answer, `[2]` in Part B) | merchant of record | the complaints policy, which is otherwise written |
| 6 | `[WITHDRAWAL FUNCTION URL]` — only if such a function exists | merchant of record | the Art 11a paragraph; if there is none, delete the paragraph rather than promise it |
| 7 | `[TRADING NAME]`, `[EMAIL]` | you | the developer half of the seller split |
| 8 | `[URL]`, `[WITHDRAWAL URL]`, `[REQUIREMENTS URL]`, `[ARCHIVE URL]` — four public addresses that do not exist yet | you, plus the hosting plan in **Where these are hosted** below | every link the page and the checkout carry; a link a buyer cannot open is information not given |
| 9 | ~~the withdrawal variant~~ **decided 2026-11-29: hold the key 14 days for every buyer.** Parts A, B and D already read that way; the test order now only confirms the checkout can state a 14-day delivery date and asks for no consent | you, verified by the test order | the withdrawal sections of A and B, which no longer describe any consent the buyer could give |

Seventeen tokens, one price table, one ADR answer, one variant decision, four URLs.
Items 1–6 are one email to the provider; items 7–8 are an afternoon of hosting; item
9 needs a real test order to answer, because whether consent is recorded per order
is the provider's behaviour, not ours.

### Order to do them in

1. **The provider email** (items 1–6, plus 9's question about per-order consent).
   Draft it from Part D, which is already the checklist those answers fill in.
2. **Hosting** (item 8) once the text is final — the URLs must be public and
   permanent, because the checkout links them and the receipt records them.
3. **The test order**, which now verifies the decision rather than making it: the
   checkout must state a delivery date 14 days out and must not ask for a
   digital-content consent. If it cannot state a date or insists on a consent
   box, that is a provider limit to solve before go-live, not a reason to change
   the copy back.
4. **Item 3 last**, so the table is filled once, against the checkout that will
   actually take the money.

## About the rule

The product page, the requirements statement and the withdrawal page are not
marketing copy — they are the text a buyer's contract contains, each kept as a
dated file. Under Article 6(5) of Directive 2011/83/EU the information given
before the contract "shall form an integral part of the distance or
off-premises contract and shall not be altered unless the contracting parties
expressly agree otherwise".

That turns every change into a versioning problem. A buyer's contract contains
the page **as it read when they bought**, so:

- **A published version is never edited.** Not to fix a typo, not to update a
  price, not to correct a placeholder. The file that has been live is frozen.
- **Every change is a new dated file** in this folder, and the footer version on
  the page itself is bumped to match the file name.
- **The checkout links the version current at the time of that sale**, and the
  receipt records which version that was — version number, date and URL. A
  consumer who bought in March must still be able to read the March text.
- **Older versions stay hosted** at their own URLs for as long as a sale made
  under them could still be argued about. Deleting one silently alters a
  contract, which is the thing Art 6(5) forbids.

## Versions

A version is a set of dated files, one per published document, plus the internal
note:

| part | where | what it is | published? |
| -- | -- | -- | -- |
| A | `2026-11-29-v1.md`, Part A | the product page | yes, buyer-facing |
| B | `withdrawal/2026-11-29-v1.md` | the withdrawal page: the Annex I(A) instructions, the Annex I(B) form, the conditions that end the 14 days early, the Art 11a route | yes, buyer-facing, linked from A and from the checkout |
| C | `2026-11-29-v1.md`, Part C | the requirements statement, and the line the checkout must show | yes, buyer-facing, quoted in A and linked from the checkout |
| D | `2026-11-29-v1.md`, Part D | the briefing note sent to the merchant of record | **no** — internal, never linked |

| version | date | files | notes |
| -- | -- | -- | -- |
| 1 | 2026-11-29 | `2026-11-29-v1.md`, `withdrawal/2026-11-29-v1.md` | First version written to satisfy Art 6(1): per-market tax-inclusive price and charge currency, seller identity with telephone, complaints policy and ADR line, licence duration, withdrawal with contact and the Annex I(B) form, the Art 11a function, refund timing, and the requirements stated on the page including Export's own. Part C is the Art 12(4) statement the seller's checkout must link. **Never live; no sales were made under it.** Superseded the same day by the free model - Export is free and nothing is sold - and kept as the skeleton the Server's page is built from. |

The withdrawal page is its own file because it is its own published URL: a buyer
must be able to open it without the product page, a complaint handler must be able
to quote it, and the checkout links it directly. It still versions **with** A and
C — one version number, one date, one commit — because A links it and it cites the
licence; parts B of later versions go in the same folder as
`withdrawal/<date>-vN.md`. The consolidated file keeps a pointer to it and never a
second copy, so the text cannot diverge between the page a buyer reads and the
file the archive serves.

Part D is tied to the same version but is not part of any contract — it is the
checklist the provider was measured against, kept next to the text it describes
so the two do not drift.

## Where these are hosted

A static site, one project, dated paths, on the Freebuff Sites host (Cloudflare
behind it). Nothing here needs a server: the three documents are HTML generated
from these Markdown files, plus an archive index.

**Why not the alternatives.** Raw GitHub URLs are served as `text/plain` with no
navigation and a content type a browser may download rather than display — fine
for a JSON pack, wrong for a page a buyer is told to read. GitHub Pages would work
technically but needs a public repository for the site, and the handoff rule in
`AGENTS.md` says two public repos exist and nothing else; adding a third for
contract text is a decision to take deliberately, not as a side effect of hosting.
Mixing it into `savitar-language-packs` would put prose in a data-only repo that
the player fetches packs from — rejected.

### The URL shape

One origin, a folder per document, a dated folder per version. The date is in the
path so a version can never be overwritten:

| token | path | example (once the site exists) |
| -- | -- | -- |
| `[URL]` | `/terms/<date>-v<n>/` | `https://<site>.freebuff.app/terms/2026-11-29-v1/` |
| `[WITHDRAWAL URL]` | `/withdrawal/<date>-v<n>/` | `https://<site>.freebuff.app/withdrawal/2026-11-29-v1/` |
| `[REQUIREMENTS URL]` | `/requirements/<date>-v<n>/` | `https://<site>.freebuff.app/requirements/2026-11-29-v1/` |
| `[ARCHIVE URL]` | `/archive/` | `https://<site>.freebuff.app/archive/` |

Each page ends in a trailing slash and is its own `index.html`, so
`/terms/2026-11-29-v1` and `/terms/2026-11-29-v1/` both resolve — a checkout that
trims or keeps the slash cannot break the link. `/` redirects to `/archive/`, and
`/terms/` (no version) may redirect to the newest version for convenience, but the
URL the checkout links and the receipt records is always the dated one.

A custom domain (`savitar.example`) is recommended before the first sale: it makes
the address independent of the host, so moving hosts later is a DNS change plus
301s from the old paths rather than a contract pointing at a dead origin. The
platform URL stays live as an alias either way.

### Exact steps

The tokens split into two groups by *when their value exists*, and that is the
order. Everything whose value is known without a website is filled in the files
first; the four URL tokens cannot be filled in the files at all until an origin
exists, so the builder supplies them from `--origin` and the files keep the tokens.

**Before anything is deployed** — items 1–7 of the status list, all in the
Markdown files: the seller's name, address, registration, VAT number, phone and
support email; `[TRADING NAME]` and `[EMAIL]`; `[charge currency]`; the price
table; the complaints windows; the ADR answer; `[WITHDRAWAL FUNCTION URL]` if the
seller has one. A dated path published with `[MOR LEGAL NAME]` in it freezes that
into a contract.

**After an origin exists** — items 8's four tokens, written by the builder, never
by hand:

1. **Create the site and read its production URL.** Creating is not publishing;
   it returns the address the pages will live at, and that address is the only
   thing the URL tokens need. If your host will not show a URL before the first
   upload, deploy one placeholder page, note the URL, and carry on — a preview is
   not published, so nothing is frozen by doing it.
2. **Generate the HTML with `--origin`.** `bench/build-store-site.py --origin
   https://<site>` reads the three Markdown files, replaces `[URL]`,
   `[WITHDRAWAL URL]`, `[REQUIREMENTS URL]` and `[ARCHIVE URL]` with the dated
   paths on that origin, and writes `site/terms/2026-11-29-v1/index.html`,
   `site/withdrawal/…`, `site/requirements/…` and `site/archive/index.html`.
   It refuses to write if any **other** named token survives — the rest of the
   table in `2026-11-29-v1.md`, checked by name, so a token added there is checked
   without touching the script.

   That builder is `bench/build-store-site.py`, and it is in the tree now, so an
   origin is the only thing its first real run waits for. Beyond the token check it
   also refuses a **bracketed price** - `[€9.19]` and friends are item 3 in bracket
   form, and a page published with one is a price nobody agreed to - drops each
   file's H1 and the publication lead above it (the page's own header carries the
   version and date instead), leaves out the seller-facing "The line the seller's
   checkout must carry" section of Part C, and keeps Part D unpublished. `--store`
   points it at a copy for a dry run, `--out` at another folder; both were used to
   check the rendering before any answer existed. The pages' links to each other are relative, so an
   origin that changes later does not break navigation inside the archive. Same
   text, one stylesheet, no JavaScript.

   **It does not reject brackets in general, because the published text has some
   that are meant to stay:**

   - the Annex I(B) form's dotted fill-in fields, `[........................]` and
     the order-reference / date / name / address lines beside them;
   - the complaints windows as they are written today, `[5]` and `[15]` in Part A
     and `[2]` in Part B — numbers the seller's answer replaces, not placeholders
     of the `[MOR …]` kind;
   - the ADR either/or line, which is an instruction to the seller inside the
     sentence, so it reads as a bracket until they answer it.

   A rule of "no brackets at all" would therefore reject a finished page. What it
   would also miss is the last two: the windows and the ADR line are tracked in
   the status list above (items 4 and 5) and are answered by a person reading the
   page, not by the builder.
3. **Deploy a preview of that build.** A new site gets an isolated preview
   environment; the deploy manifest points at `site/`. The preview has its own
   address, and the pages name the production one — so what preview proves is the
   rendering, the links and the absence of tokens, not the final hostname.
4. **Verify before publishing** — the check is per URL, not per deploy:
   each path returns `200` with `content-type: text/html`; the page's own links to
   the other two resolve; the archive lists the version; no **named token**
   appears in the rendered text (the form's dotted fields and the ADR sentence
   stay as they are); and the dated path works without the trailing slash.
5. **Publish production** once you authorise it. Preview and production are
   separate environments with separate URLs: the checkout must link
   **production**, never a preview address, because previews can be unpublished.
6. **Record the origin in the order data** with the version, so a receipt says
   `2026-11-29-v1` and where it was readable, not just that something was agreed.
7. **A custom domain is decided before v1, not after.** The pages carry whichever
   origin was passed to `--origin`, and that text is frozen: if v1 is built
   against the platform URL and a domain is added later, the checkout can point at
   the domain (it is a link, not text) but the page will still name the platform
   host — so either build v1 with the domain once DNS is ready, or accept that the
   text names the platform URL and keep that URL serving for good. Rebuilding the
   same text against a new origin is a change to the text, which is a new version,
   not an edit to a published one.

### Permanence, which is the actual requirement

Article 6(5) forbids altering the information, which a dead link achieves as
surely as an edit:

- **Never unpublish an environment that has sold anything.** Unpublishing stops
  serving within about 30 seconds while keeping the data; for contract text that is
  an outage, not a cleanup.
- **Never reuse a path.** A new version gets a new dated folder; the old folder's
  bytes never change, not even to fix a typo.
- **Never delete an old version** while a sale made under it could still be argued
  about — which, given a two-year guarantee and a longer limitation period in some
  countries, means permanently.
- **If the host ever changes,** keep the old paths answering with 301s to the
  equivalent dated paths on the new origin. A redirect is not an alteration.
- **Keep a copy on disk.** This folder is the source; the site is a rendering of
  it. If both are lost, the contract text is lost.

## What this folder does not yet hold

- **The receipt snapshot.** Art 6(5) needs the version that was in force for a
  given sale, which means the order record has to carry it — that is a checkout
  and provider question, not a file in this repo.


## Before publishing a version

1. Replace every **named token** — the `[MOR …]` family, `[TRADING NAME]`,
   `[EMAIL]`, `[charge currency]`, `[WITHDRAWAL FUNCTION URL]` and the four URLs.
   One of those frozen is in someone's contract. The other brackets are part of the
   text: the form's fill-in fields, and the bracketed wording of the complaints
   windows and the ADR line, which the seller's answers settle.
2. Check the prices against the merchant of record's own price list, VAT
   included, per market — the checkout's total governs, so the two must agree.
3. Make sure the archive will be **public and permanent**. If the player
   repository is private, these files must be mirrored to the public site at
   stable URLs, because a checkout that links a page a buyer cannot open has not
   given them the information.
4. Record the new row in the table above in the same commit.

## A caution about "the current version"

The page must not be reachable at one mutable URL that changes under the buyer.
`/terms` may redirect to the current version for convenience, but the URL the
checkout links and the receipt records has to be the dated one, or the version
captured with the order is meaningless.
