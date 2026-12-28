# Savitar Player

[English](README.md) · [Deutsch](README.de.md) · [Español](README.es.md) ·
[Português (Brasil)](README.pt-BR.md) · [Русский](README.ru.md) · [简体中文](README.zh-CN.md)

**A Windows video player built for the picture.** Free, no account, no telemetry, no upsell — every
feature open to everyone, on Windows 10 and 11, x64.

Savitar Player does the things most players leave to a second program, at the same time and while the
film keeps playing:

- **Smooth motion** — frames generated in real time, so a 24 fps film moves with the clarity of a
  higher frame rate, without the soap-opera smear.
- **Sharper, cleaner picture** — upscaling, debanding and dithering applied where they help, at the
  film's own resolution rather than a compromise the player picks for you.
- **HDR that fits the screen you own** — brightness and black level resolved from your display, then
  calibrated with reference ramps and a live readout, so highlights land where they should instead of
  where a preset guesses.
- **Audio that fits the room** — a per-speaker equaliser, night mode, and surround downmixed through a
  measured head-related filter.
- **Subtitles without the hunt** — automatic subtitles timed to the words as they are spoken, and
  translation into your language when a film has none you can read.
- **Watch together** — a watch party over your own network: both rooms see the same frame and hear the
  same moment.
- **Export** — clips and stills written straight from the player, hardware-accelerated where your GPU
  offers it.

And it tells you the truth about what it is doing: a live drop counter with one concrete suggestion
when the picture struggles, a bug report that carries your build and log with your file names already
removed, and no analytics of any kind.

![Savitar Player playing a film with the sidebar open](https://savitar-player.pages.dev/assets/player-main.jpg)

![Trim Mode in Savitar Player](https://savitar-player.pages.dev/assets/player-trim.jpg)

## Download

This repository is the player's download page, not its source: it carries the releases and the notes,
and the player's code is not published here.

Get the installer or the portable zip from the **[latest release](../../releases/latest)**. Both are
listed with their sizes, and their SHA-256 is in `SHA256SUMS.txt` on that same release, so you can
check exactly what you downloaded (`sha256sum -c SHA256SUMS.txt`). The same files, the release notes
for each beta and a gallery of stills are on the website, **<https://savitar-player.pages.dev>**.

[**Discord**](https://discord.gg/g5HzuXYPAs) for help, release pings and film talk ·
[**Ko-fi**](https://ko-fi.com/savitarmedia) if you want to leave a tip, which buys nothing but is
appreciated.

- **Installer** — needs no administrator password, installs for the current user, and offers
  *Install for all users* if you would rather it went to Program Files.
- **Portable zip** — unpack it anywhere and run `SavitarPlayer.exe`. Nothing to install.

The download is not code-signed yet, so Windows SmartScreen will warn you the first time. Check the
hash against the published one and you know precisely what you have.

## Verify your download

The download is not signed with a certificate yet, so Windows SmartScreen warns the first time you
run it. Check the file yourself first:

1. Download `SHA256SUMS.txt` from the same release as the file.
2. In PowerShell, run `Get-FileHash .\SavitarPlayer-<version>-setup.exe -Algorithm SHA256` (use the zip
   name for the zip) and compare the result with the matching line in `SHA256SUMS.txt`.
3. For a second opinion, upload the file to [VirusTotal](https://www.virustotal.com/). A new unsigned
   build often gets one to three warnings from scanners that flag any unsigned file; the matching
   SHA-256 is what proves you have the file we published.

## What is in the folder

The portable zip unpacks to the player's whole world. `SHA256SUMS.txt` inside it holds the SHA-256 of
every file, so any single file can be checked on its own.

| File or folder | What it is |
|---|---|
| `SavitarPlayer.exe` | The player. Nothing else needs to be run by hand. |
| `mpv\` | The playback engine, with its own `mpv.com` for a console run and its config. |
| `vapoursynth\` | The script runtime the picture filters and frame generation are written in. |
| `ffmpeg\` | Used for exporting clips and stills, and for reading a file's audio for the waveform. |
| `asr\` | The speech recogniser used by automatic subtitles. |
| `translate\` | The translation worker used when a film has no subtitles you can read. |
| `licenses\`, `NOTICE.txt`, `LICENSE.txt` | Every bundled component with its licence and source, and the player's own terms. |
| `packages\` | Created when the player downloads a compute pack, speech model or translation model. Absent until then, and never part of the zip. |
| `SHA256SUMS.txt` | The SHA-256 of every file in the payload. |
| `frame-generation.vpy` | Written beside mpv while a generated picture is playing, and gone when it is not. Not shipped. |

Settings, the log and the downloaded packs live in `%LOCALAPPDATA%\SavitarPlayer\` for every copy,
so the portable zip and an installed copy share one set of preferences.

## What your PC needs

- Windows 11, or Windows 10 64-bit from version 1607. x64 only.
- A GPU with DirectX 11 support and a current driver.
- 8 GB of RAM.
- About 700 MB of free disk space.

Nothing else is needed: the .NET runtime and the Visual C++ runtime it links travel in the player's
own folder, so there is no .NET download and no redistributable to install.

The heavier picture features are optional and never switch themselves on: frame generation runs on any
Vulkan 1.2 card, and the alternative compute pack for it is downloaded from inside the player if you
want it. Automatic subtitles and translation are a separate pack, also fetched on request.

## If something goes wrong

- **Windows says it protected your PC.** The download is not code-signed yet. Choose *More info* →
  *Run anyway*, or use the portable zip. Checking the hash against `SHA256SUMS.txt` tells you more
  than the warning does.
- **The installer refuses `C:\Program Files`.** That folder needs the machine-wide install. Go back to
  the account page and choose *Install for all users*; it asks Windows for permission once and puts
  the player in `C:\Program Files\SavitarPlayer`.
- **A pack downloaded into `%LOCALAPPDATA%\SavitarPlayer\packages\compute-pack` instead of the player's
  folder.** That is correct behaviour, not a stray download: a Program Files install is read-only for
  a standard user, so the player keeps its packs where it may write. The Quality card names the folder
  it found.
- **A film opens but nothing plays.** Open Preferences → ABOUT and press *Report a bug*: it attaches
  the build, the log and `diagnostics.txt`, with your file names already removed. The same files are
  in `%LOCALAPPDATA%\SavitarPlayer\` (`app.log`, `diagnostics.txt`, `dumps\` for an mpv crash).
- **A second copy of the player.** Two windows can open different films at once; the setting is
  Preferences → PLAYBACK → *Open multiple instances*.
- **Smooth motion does nothing.** Frame generation needs a Vulkan 1.2 card; the drop counter under the
  picture says what the machine is doing, and the Quality card says whether a generator is running.
- **Running it from inside the zip.** Unpack it first and run it from a folder of its own: a player
  started from inside the archive cannot write the files it needs beside itself.
- **Starting over.** Preferences → RESET → *Reset to defaults & clear data* restores a fresh install and removes logs, caches and downloaded packs; *Delete compute pack* removes only the compute pack. Deleting `%LOCALAPPDATA%\SavitarPlayer\` does the same by hand; the installed program stays untouched until it is uninstalled.

## Support

- **Bug reports:** [the reports tracker](../../../savitar-player-reports/issues)
- **Issues on this repository are closed.** It only carries releases; use the reports tracker above or the player's own button.
- **The player's own Report a bug button** attaches the build and the log, with your file names already
  removed, and nothing about you leaves the machine.

## Licence

Free use of every feature; nothing is sold. The full terms — `LICENSE.txt`, version 5 — ship beside
`SavitarPlayer.exe` and are readable from Preferences → ABOUT.
