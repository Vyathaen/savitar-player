# Release plan

Plan and one decision record. Written 2026-11-29 against `dist` 0.60.81, `dev` 0.60.76, and revised the same day: **the player is free, with no gate on Export**, and what is sold later is a Theme Pack and then a Server. Sections 2–4 describe a gate that is built and now dormant; section 1 is the model in force.

The plan created four things the tree lacked — an installer, a key screen, an entitlement check, a donate address — and all four are built. What it no longer creates is a paid feature.

## 1. Free and paid

| free | paid, later |
| -- | -- |
| playback, every codec mpv handles | — |
| frame generation (Vulkan RIFE, PyTorch packs) | **Theme Packs** — colours, a control look and a backdrop image, sold as a download, no key — *not built* |
| upscaling, debanding, HDR, calibration | **Savitar Server** — the Library: this PC as a catalogue server for your own films, LAN only — *not built, and not before there is an audience* |
| subtitles, translation, stills, trimming, playlists, autoplay, tour, **Export** | |
| language packs | |
| **Watch Party 1:1 — host and join** | |
| | *nothing is sold today: the two right-hand rows are unbuilt, unadvertised, and carry no price* |

The line in one sentence: **the player is free and whole, with no key; what is sold later is art, and then a server.**

Why the gate came out (2026-11-29):

- **Nothing was ever taken away.** No published build carried a key check: `dist` 0.60.81 opens Export for everyone, and the gate exists only in `dev`, where it locks it for anyone with no key. So there is no buyer to keep and no feature to withdraw — nobody loses anything by the gate going, which is what made the decision cheap rather than brave.
- **A gate with no audience earns nothing and still costs the storefront.** Step 7's merchant-of-record onboarding, withdrawal function, per-market price list and contract text were all waiting on a first customer who does not exist. The player has been used by one person, so the gate's revenue would have been exactly zero while its paperwork was already real.

**What is sold later**

- **Theme Packs — art, not function.** A theme is already a file: `ThemeService` copies its built-ins into `%LOCALAPPDATA%\SavitarPlayer\themes` on first run, anything dropped there appears in the Themes menu the next time it opens, and a definition is an id, a name, ~35 colour tokens, a shipped `buttons` look, an optional material and an optional backdrop image with a dim value — `ThemePalette.TryParse` reads colours and nothing that can move, resize or break a control. So a pack is a JSON file plus a 4K image, sold as a download: no key, no activation, no account, and a player without one behaves exactly the same. It can be copied to a friend; the price is set knowing that, and the value is the artwork, never enforcement.
- **Savitar Server — the Library, once there is an audience.** The one feature here that strands: an index, posters, resume points, transcoding and several devices browsing one catalogue are why a household would pay, and one purchase per household matches who runs a server. Licence v3 already names `Library` as a feature, so the day it ships nothing new is designed — the check sits at server start, the price is a household price (~€29–39), and step 7 comes back to life that day. It is not built, and it is not advertised until it is.

**Rules that follow**

- **One-off, not recurring.** No subscription, no renewal, no server-side check: the licence format already names features, so a buyer who adds the Library later is re-issued the same licence id with `Library` in its feature set — one key, one line of history, no account. A gate on code we ship is a speed bump and is priced as one; do not build accounts or DRM to defend it.
- **Package, don't stack.** One price buys the whole paid thing: a Theme Pack is art priced on its own, and a Server key carries `Library` alone — never a per-device, per-seat or per-year ladder. Selling one customer three times is the worst result of a one-off model, and the one thing a buyer resents paying for separately is a skin.
- Theme Packs and the Server don't exist. Not in the licence, not in the store copy, not in an ad, not in the download description. They become paid the day they ship — and a Theme Pack is a download, not a key.
- Licence v3 sells **nothing**: the player is free of charge with every feature open, 1:1 included. `Entitlement` and the key format stay compiled in for the Server, and nothing shipped asks them for a verdict: `ExportAllowed()` returns true without reading a key (2026-11-29). The ABOUT card's licence row and the tip card's key link went with it, so there is no route to `UnlockDialog` left in the interface.
- The product page in `docs/store/` is marked superseded at its own head (2026-11-29) and its free/paid paragraph now reads "Nothing is sold". It is still **not published**: it is the skeleton the Server's page is cut from, when the Server exists, and until then the site carries the download page and the tip (section 5). The withdrawal page carries the same note.

The tip in section 4 is the only money that exists today, and it stays a tip: it unlocks nothing and the player works the same either way. A paid Theme Pack is the next step precisely because it needs no key — the file is the product — and a supporters list, if one is ever wanted, can be a JSON file served from the packs repository rather than a backend. Neither is a feature gate.

Money: nothing today. The €9.19 export licence is withdrawn as a plan — it was a guess, and the freemium arithmetic it rested on was an argument for a free version for the paid one to link to, which the whole player now is. A Theme Pack is priced as art (€10–15, one-off, no refunds, shared when it is shared) and the Server as a household purchase (~€29–39) once it exists. Donations track audience size, so the lever is discovery, not the model: the model above is the one that subtracts least from it.

**Dormant in the tree, and what the Server re-cuts**

| piece | today | when the Server ships |
| -- | -- | -- |
| `Entitlement`, the key format, `bench/licence-keys.ps1` | compiled in; the signing tool still issues keys | unchanged — `LicenceFeature.Library` is already there |
| `ExportAllowed()` on both doors to Export | answers `true` without reading a key, so the clip window opens with no licence on the PC | not used; kept as the single door a later paid feature asks |
| `UnlockDialog` + its 14 strings in 7 packs | unreachable in practice: `SellerName`, `CheckoutUrl`, `WithdrawalUrl`, `SupportUrl` are all empty, so every line that needs one hides | repointed at the Server — same card, same field, same `Verify` |
| Preferences → ABOUT, the **EXPORT LICENCE** row | gone (2026-11-29): the section, its status line and its `Enter a key` button are out of `PreferencesWindow.xaml`, so the card cannot open from here | reinstated against `LicenceFeature.Library` — same status line, same button |
| `CommunityLinks.TipUrl` | live; the only money in the app, and the heart is a link - a press hands the browser the page (2026-11-30; the `DonateDialog` card that used to stand in front of it is gone) | unchanged, pointing at the Ko-fi page |
| `LICENSE.txt` section 3, *Paid add-ons* | **re-cut as v4, then v5 (both 2026-11-29)**: section 3 is *Nothing is sold - the paid product is the Savitar Server*, 2e grants clip export, section 8 reads as what a free copy can expect, and 3c says the Server is not built or on sale and ships under its own version naming its seller | **re-cut again** when the Server ships: that version states the price, the seller and that purchase's withdrawal and guarantee, with its own §12 entry |
| `docs/store/` pages and `bench/build-store-site.py` | written, unpublished, sells Export at €9.19 | **re-cut** against the Server and its price; the builder itself needs no change |
| step 7, the merchant of record | **deferred** | live again: Paddle, per-market prices, the withdrawal function, a test order |

## 2. The gate

One key, one check, one card.

- The MoR emails a key after the hold. The player stores it in `settings.json`, verifies it offline against a public key compiled in, and calls no network.
- The key is `SVTR1.<payload>.<signature>`: base64url JSON of product id, licence id, issue date and **feature set**, signed with ECDSA P-256 over those exact bytes, checked against a public key compiled in (`PublicKeyBase64`). No expiry, no clock check — a licence that dies because a PC's date is wrong is a support case. `Entitlement.IsUnlocked(LicenceFeature.Export)` today, `Library` later, Steam DLC later; a boolean would force a key re-cut.
- The private key is not in the tree: `bench/licence-keys/` (ignored by its own `.gitignore`) holds it, and `bench/licence-keys.ps1 -New` / `-Issue LIC-… -Features export` / `-Check` make and test keys. **Back `bench/licence-keys/private.pem` up, off this machine.** It exists in exactly one place - that folder, ignored by git - and no repo, `dist` or copy in the tree holds one, so a dead disk ends the business until it is sorted: no private key, no key to sign, nothing to sell. Keep one encrypted copy somewhere that is not this PC (a password manager, an offline disk) and drop it back in that folder to issue again; `public.txt` beside it is only a convenience, the player compiles its own copy in. **If it is lost the pair cannot be continued:** a new one means a new `PublicKeyBase64`, so a new build must ship before any new key works - a release, not a patch - and every key already sold was signed by the dead pair and will not open that build, so each past buyer needs a key re-issued under the new one, while anyone still on the old build keeps unlocking with the key they have. Signing another key is free and instant; re-issuing a customer list is not.
- **Nothing checks any more** (2026-11-29): Export used to check when the dialog opened, so the button explained itself instead of failing mid-encode; the Server will check when its server starts; 1:1 never checks.
- Both doors to Export - the Trim Mode button and `OpenTrimExportDialog`, which is the only thing that opens the clip window - ask one helper, `ExportAllowed()`, which shows the card and returns false when the feature is locked. A second way into Export added later calls the same helper and cannot forget the check; there is nothing to remember at the call site. Nothing else in the player consults `Entitlement` at all: the watch party card, the share path, trimming and the tour hold no licence reference, so 1:1 is free by construction and not by a check that happens to pass.

## 3. The paywall card

One card, opened by whichever locked feature was asked for. Strings are pack keys and go into `Languages/*.json` verbatim.

| string | where |
| -- | -- |
| `Unlock Export` | title, 20 px semibold |
| `One payment, no subscription, no expiry. Everything else stays free.` | first line |
| `Export writes H.264, HEVC, AV1 or VP9 at the size you choose.` | bullet 1 |
| `Your files stay on your PC. Nothing is uploaded, and no account is needed.` | bullet 2 |
| `Your key arrives by email within 14 days of purchase. That wait is the 14-day withdrawal period, and it applies to every buyer.` | the hold |
| `Buy a licence` | primary button |
| `Enter a key` | secondary button |
| `I bought it and no key arrived` | refund route |
| `Sold by {0}. Licence for one person, on the computers they use.` | footer, `{0}` = MoR |
| `Terms and withdrawal` | link to `[WITHDRAWAL URL]` |
| `This key does not match this build.` | key error |
| `Key accepted. Export is unlocked on this PC.` | success |

Modeless `ToolCard`, 420 px, closes on click-away. Buy opens the system browser at the MoR checkout — no embedded web view. `Enter a key` swaps the bullets for one `TextBox` + `Unlock`.

The card is `UnlockDialog`, opened by the locked feature's own button. Its seller name, checkout, support and withdrawal addresses are four constants at the top of its code-behind and every line that needs one hides itself while it is empty, so an unfilled card cannot print a placeholder at a buyer; that is the only place to fill them in.

Until 2026-11-29 the card was also reachable from Preferences -> ABOUT, under **EXPORT LICENCE** — that row is now gone, so `ShowUnlockCard()` has no caller in the shipped interface, though the method and the card are kept whole for the Server. It worked like this: one line said whether Export was unlocked and which licence id is in force (`Export is unlocked on this PC · LIC-2026-0001`), the button reads `Enter a key` or `Replace key`, and both open this same card. That is the route for a key that arrives after the player was closed, or for a buyer who pasted a wrong one and has no locked button in front of them; it reads `Entitlement.Current`, so there is still one verdict in the process.

Never on this card: a price (the checkout's total governs), "instant delivery" (there is a hold), "free trial", or anything calling the free tier temporary.

## 4. Donate

A tip, not a purchase: unlocks nothing, not refundable, and says so.

| string | where |
| -- | -- |
| `Support Savitar Player` | sidebar tooltip, card title |
| `A one-off tip. Nothing is unlocked by it, and the player works the same either way.` | card body - the card is gone since 2026-11-30, the key stays in the packs |
| `Open the tip page` | card button - gone with the card, the key stays in the packs |
| `Already bought a licence? Enter your key` | card link that opened the unlock card — **removed from the card on 2026-11-29**, key stays in the packs |
| `Unlock Export` | card button, the sale beside the tip (already a shipped string) |

The address is one constant, `CommunityLinks.TipUrl`, which carries `https://ko-fi.com/savitarmedia` (set 2026-11-29, replacing a `paypal.me` link set the same day - the reasoning is below). The title bar's heart opens it directly, with no web view and no card in between (2026-11-30: the `DonateDialog` card that used to stand here only asked the reader to press a second button, so it is gone). While the constant is empty `TipAvailable` is false and the button is `Collapsed` outright, so a build with no tip page shows no tip button at all rather than one that does nothing.

**Why Ko-fi, and not `paypal.me`.** The `paypal.me` link was picked because it needed no business account and no page that could not be edited - true, and beside the point. A personal PayPal.Me page **prints the account's name and city** to anyone who opens it, and it takes only PayPal, so a donor with a card and no PayPal account is lost. Ko-fi shows a display name the owner chooses, and a tip can be paid by card (Stripe) or by PayPal. On Ko-fi **Free** a one-off tip carries **0 % service fee** - only the processor's, about 2.9 % + €0.25 on Stripe and 3.49 % + a fixed fee on PayPal - but new accounts start on **Standard**, which takes 5 % of everything until it is switched off in Settings → Payment. Ko-fi never holds the money: it lands straight in the owner's own PayPal or Stripe account.

**Ko-fi is not a merchant of record**, and that is the limit worth writing down. It is a payment page, so VAT and consumer law on anything sold through it are the seller's, not Ko-fi's. For a tip that costs nothing - a voluntary gift is not a supply. For the **Theme Pack** it would: a €10–15 digital download to EU consumers sold through Ko-fi means the owner registered for OSS and remitting VAT per market, and the withdrawal information would be his to write. When the pack is sold to strangers it goes through a real MoR (Paddle) like the Server, which is the same step 7 this plan defers - **Ko-fi stays the tip page and nothing else**.

The card also offers the **sale** beside the tip: an `Unlock Export` button on its own row above Close and the tip page, drawn only while `UnlockDialog.CheckoutUrl` names a checkout — the unlock card's constant, so both cards name the same seller and the buyer's contract cannot disagree with a button here. It carries **no price**, by the same rule section 3 applies to the paywall: the checkout's total governs, and a figure compiled in would be wrong the day a price or a VAT rate changed. Measured in `dev`: with a temporary `https://example.com/checkout` the row drew `Export freischalten` — the string the packs already carry, so no new translation — the click opened the browser and logged `14:38:22.505 donate: opened the checkout https://example.com/checkout`; with the constant back at empty the row is absent from the card and only Close and the tip page remain. The tip button lost its accent chip when the sale joined the card, so it offers one primary action.

Seven packs: en, bg, de, es, fr, pt, ru. The other five fall back to English, which is what `UiTranslator` is for. Publish through `bench/pack-languages.py` + the uploader, or the manifest gate refuses the pack. The six hand-written packs carry all four strings (429 / 435), published in pull request #3 (squash `1b64bbf`). The link exists because a buyer who opens the tip card is looking for the key, not a tip: it closes the card and calls the player's own `ShowUnlockCard()`, which is the card with the field, the verification and the settings write — and the tip's own line still says it unlocks nothing. Closed first on purpose: the activation that follows takes its list of open cards before the unlock card exists, so the click cannot dismiss the card it opened (measured in `dev`, German: `Lizenz schon gekauft? Schlüssel eingeben` read on the card, `Export freischalten` opened on the click, `donate: handed over to the unlock card` in the instance log). **Step 5 is done**: the address is in `TipUrl`, and a `dev` run in German showed the heart in the title bar (`DonateButton`, 45x45, on screen and enabled), opened `Savitar Player unterstützen` with `Ein einmaliger Beitrag. Er schaltet nichts frei, und der Player funktioniert so oder so gleich.` and `Schließen` / `Beitragsseite öffnen`, and `Beitragsseite öffnen` closed the card while the browser came up on PayPal.Me with `13:53:28.190 donate: opened https://paypal.me/VladislavAntonov1553` in the instance log (that run was against the `paypal.me` address; it was replaced by the Ko-fi page the same day, and the log line now ends `donate: opened https://ko-fi.com/savitarmedia`).

## 5. Website

Static, one site, dated paths for anything a contract contains (`docs/store/README.md`).

| page | path | contract |
| -- | -- | -- |
| Home | `/` | no |
| Download — installer, size, SHA-256, requirements, unsigned note | `/download` | no |
| Product page (`docs/store/2026-11-29-v1.md`) | `/terms/<date>-v<n>/` | **yes** |
| Requirements (Part C) | `/requirements/<date>-v<n>/` | **yes** |
| Withdrawal (`docs/store/withdrawal/`) | `/withdrawal/<date>-v<n>/` | **yes** |
| Archive — every dated version, linked forever | `/archive/` | no |
| Donate | `/donate` | no |
| Changelog | `/changelog` | no |
| Key recovery → the MoR's support, not ours | `/key` | no |

No account, no analytics, no cookies. Nothing here takes a card; the checkout is the MoR's page.

## 6. GitHub release

Per version, in order:

1. Bump `<Version>`; write `docs/history/<NNN>-<version>.md` + index row; update both READMEs and `AGENTS.md`.
2. Both gates: `dotnet run --project tests/SavitarPlayer.Tests -c Release` (518 checks) and `bench/smoke-test.ps1` against `dist`. A failure blocks the release.
3. `dotnet publish -c Release -r win-x64 --self-contained true -o SavitarPlayer/dist`, then `bench/pack-release.py`.
4. `bench/pack-installer.ps1` around Inno Setup 6, `lzma2/max` solid, two install modes. **Per-user is the default** (`PrivilegesRequired=lowest`, no UAC prompt) and lands in `%LOCALAPPDATA%\Programs\SavitarPlayer` — not `%LOCALAPPDATA%\SavitarPlayer`, which is the player's own data (settings, log, shaders, dumps, downloaded language packs) and which an uninstaller must never own; a test install then uninstall left `settings.json` in place. **`C:\Program Files\SavitarPlayer` needs the machine-wide install**, chosen on the account page the wizard now opens with (`PrivilegesRequiredOverridesAllowed=dialog commandline`) or given as `/ALLUSERS` on the command line; that one elevates once, writes an `HKLM` uninstall entry, and was driven end to end (480 files, `InstallLocation C:\Program Files\SavitarPlayer\`, clean uninstall, then a re-install whose `app.log` reads `build: DEV 0.60.81 from C:\Program Files\SavitarPlayer\`). Typing a Program Files path while still in the per-user mode no longer dies with a bare "Access is denied" at the first file: a `[Code]` check stops the page and says to choose *Install for all users*. A Program Files install is read-only for the user, and that path is now measured, not inferred: with Quality on (Vulkan engine) on `D:\Downloads\A.Working.Man.2025.2160p...mkv` the 0.60.81 install in `C:\Program Files\SavitarPlayer` logged `plan: source=23.976 display=47.952 sync=3 mode=Advanced note=none` and `rife script: engine Vulkan · scale 0.65 · threads 8 · concurrent 12 · gpu 0`, wrote the script to `%LOCALAPPDATA%\SavitarPlayer\frame-generation.vpy` (6,386 B) with **nothing** in `C:\Program Files\SavitarPlayer\mpv`, handed mpv the quoted absolute path (`--vf=vapoursynth=file=%66%C:\Users\…\SavitarPlayer\frame-generation.vpy`, the `%66%` being mpv's fixed-length quoting because of the drive colon), and played at `sync report: mode=Advanced fps=47.95 … avsync=0s drops=0` with GPU compute at 56 % — so the picture was generated, not just the intent logged. The payload is what `bench/pack-release.py` zips, `packages`/`compute-pack`/`*.vpy` excluded. The installer writes no file associations: the player registers its own under HKCU on every launch (`FileAssociationService`), so a second list in the setup would only drift. It writes the uninstall entry, the Start Menu group and an unchecked desktop-icon task. **Both assets land in the project root** (2026-11-30): `bench/pack-release.py` writes `SavitarPlayer-<version>-win-x64.zip` beside `SavitarPlayer-<version>-setup.exe`, where it used to land inside `SavitarPlayer\`; the zip is the portable copy and the setup is the install.
5. No code-signing certificate, so the installer is unsigned and SmartScreen warns (the wizard itself showed no elevation prompt - `PrivilegesRequired=lowest`). Say so on the download page and in the release body, and give the SHA-256 — never "click through anyway".
6. `SHA256SUMS.txt` beside the assets — written by `bench/pack-installer.ps1` once the setup exists (`<hash>  <name>`, LF, no BOM so `sha256sum -c` reads it; it lists the zip too, and a missing zip warns rather than being silently left out).
7. Upload `SavitarPlayer-<version>-win-x64.zip`, `SavitarPlayer-<version>-setup.exe` and `SHA256SUMS.txt`. Nothing else.
8. Release notes: changes, the free/paid table, the withdrawal sentence, the donate link. Paid paragraph identical to the product page.
9. Download what you uploaded, hash it, install on a clean profile, launch once.

Compute packs stay in `rife-torch-pack`, language packs in `savitar-language-packs`. No new binary in either this release.

## 7. Other stores

**Microsoft Store — the free app only.**

| field | value |
| -- | -- |
| Price | Free |
| Category | Photos & video › Video players |
| Age rating | 3+ |
| Requirements | Windows 10 1809+ / 11, x64, DX11 GPU, 8 GB RAM |
| In-app purchases | none declared; nothing is sold in the app |

Policy is not the blocker (7.20 restricts third-party purchase links for **games** and Xbox; non-game PC apps may sell in-app through their own commerce). Packaging is:

| route | signing | commerce |
| -- | -- | -- |
| MSIX | Microsoft signs at certification | our MoR key, 0% to Microsoft |
| EXE/MSI | must be CA-signed | our MoR key |
| Store commerce | Microsoft | 15% apps / 12% games, but Microsoft becomes the seller |

Two MSIX problems to solve first: `CrashDumpService` writes an HKLM `LocalDumps` key an MSIX package cannot write, and the compute-pack folder must live where the container tolerates it. **Verdict: after the installer exists and MSIX is proved on this app.** It also removes the SmartScreen drop-off for Store users.

**Steam — worth doing second, not this release.** Steam sells a free product plus paid DLC, so: free player + "Savitar Server" DLC — the only paid thing a DLC could carry now that Export is free.

| fact | value |
| -- | -- |
| Listing fee | $100 per product, recouped after $1,000 AGR |
| Split | 70/30 |
| Onboarding | 15–30 days |
| Waiting | 21 days, Coming Soon public two weeks |
| Review | 3–5 days, up to 12 |
| Playtime gate | 5 minutes through Steam within 7 days of review |
| Seller | Valve is the MoR |
| Refunds | 14 days / 2 hours, Valve's rules replace the hold |
| AI disclosure | required for the NLLB translator and any AI narration |

Consequences: no 14-day hold there (Valve delivers at once), `docs/store/` does not govern a Steam sale, and entitlement should come from `BIsSubscribedApp` on the DLC rather than a key — two sources behind the same `Entitlement`. Worse economics (~€5.4 vs ~€7.2 net), better reach, refunds handled elsewhere. Ship the compute packs as a depot or document the 1.7 GB first-use download, or review will ask.

## 8. Order of work

| # | step | needs |
| -- | -- | -- |
| 1 | Licence v3: Export paid, 1:1 hosting named free | nobody |
| 2 | Key format, keypair, `Entitlement` with feature set | nobody |
| 3 | Card + key entry, verified in the running app | nobody |
| 4 | Gate Export; leave 1:1 alone | nobody |
| 5 | Donate card + three strings × seven packs — **done**, button shows on the `paypal.me` tip address | nobody |
| 6 | Installer — **built and run** end to end on this profile; a brand-new Windows account is still untested | nobody |
| 7 | MoR go-live — **deferred** (section 1): it returns with the Server, not with a feature gate | an audience, and `docs/store/README.md` items 1–7 |
| 8 | Website deployed; four contract URLs public — **builder done** (`bench/build-store-site.py`: renders the three dated pages plus the archive, refuses to publish a named token or a bracketed price) | an origin, and hosting |
| 9 | Bump, gates, publish, GitHub release — needs no store and no MoR | 1–6; 8 for the download page alone |
| 10 | MS Store listing | a second build config |
| 11 | Steam DLC for the Server | the Server, and a first release to exist |

Step 5 is done and in the tree: the title-bar heart, shown while `CommunityLinks.TipUrl` is filled, opening the owner's Ko-fi page in the browser. It was a card until 2026-11-30 and is a plain link now; the card's four strings stay in the packs, unreachable, the way the unlock card's do. A tip is not a sale, and Ko-fi is not a merchant of record, so the Server's sale still wants one (step 7).

The paid set is settled, and it is two things rather than three: **Theme Packs** (a download, no key) and the **Server** (`Library`, a key, not built). Export is free, so nothing is bundled and licence v5 sells nothing; section 1 lists what stays dormant and what is re-cut.

Steps 1–4 are done (licence v3; the key format, feature set and signing tool; the unlock card with key entry; Export gated on both doors to it, driven in `dev` - card without a key, the clip window with one); step 5 is done (the card opens from the title bar on the `paypal.me` address); step 6's installer exists and installs, launches and uninstalls cleanly (0.60.81's `dist`, 213,780,441 B, unsigned). What step 6 could not do here is a genuinely clean profile - creating a Windows account needs admin - so the install was driven on this profile from nothing (no prior install, no uninstall entry, no Start Menu group) and the app's first launch in that install was the clean state. Step 7 is **deferred**: the player ships free, so there is no sale to open and no contract page to publish. Steps 1–6 need nobody's answer, and step 9 no longer depends on 7 or on the store. The gate itself is gone from the tree (0.60.82: `ExportAllowed()` answers `true` without reading a key), and step 7's paperwork waits for the Server.

## 9. Risks

- **A local check cannot revoke.** Refunds void the key at the MoR; the player keeps working. Never call it "activatable".
- **Unsigned installer is the biggest drop-off.** Fixing it costs a certificate per year; the alternative is being explicit.
- **Free 1:1 is a permanent giveaway.** Someone who only watches with one friend never pays. That is the cost of the demo, and it is cheap.
- **The Server brings the first paid support ticket.** Nothing ships gated, so "Export is locked" mail does not exist at all; "the server won't start" is a larger ticket than an unlock ever was, and it arrives with the audience the gate was waiting for.
- **The Library is a different product.** Serving a catalogue to remote viewers brings bandwidth, copyright and Terms questions the LAN-only rules were written to avoid. Decide those when it is built, not in this plan.
