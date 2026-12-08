# Savitar Player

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

## What your PC needs

- Windows 11, or Windows 10 64-bit. x64 only.
- A GPU with DirectX 11 support and a current driver.
- 8 GB of RAM.
- About 700 MB of free disk space.

The heavier picture features are optional and never switch themselves on: frame generation runs on any
Vulkan 1.2 card, and the alternative compute pack for it is downloaded from inside the player if you
want it. Automatic subtitles and translation are a separate pack, also fetched on request.

## Support

- **Bug reports:** [the reports tracker](../../../savitar-player-reports/issues)
- **The player's own Report a bug button** attaches the build and the log, with your file names already
  removed, and nothing about you leaves the machine.

## Licence

Free use of every feature; nothing is sold. The full terms — `LICENSE.txt`, version 5 — ship beside
`SavitarPlayer.exe` and are readable from Preferences → ABOUT.
