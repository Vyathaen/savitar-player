# Can Windows blur behind the player's window? (2026-11-27)

Question: the Frost Glass theme is meant to be real frosted glass. Can the player's
borderless WPF window have Windows composite a blur of the desktop behind it?

Short answer: not on this machine through any of the four paths tried here. The
theme therefore blurs a **capture** of what is behind the window instead
(`GlassBackdrop`). One further path - the compositor's host backdrop brush - does
produce a live blur on this build, but it composites above WPF's content, so it
cannot sit under the chrome; that measurement and the two corrections it forces on
this page are in `2026-11-27-host-backdrop-brush.md`.

## Setup

- Windows 11 26H2, build 26300. `EnableTransparency` = 1, `AppsUseLightTheme` = 0,
  so system transparency effects are on and the dark tint applies.
- A minimal WPF probe (`bench/glassprobe`) reproducing what a fluent-style WPF
  window does: `WindowStyle=None`, `Background=Transparent`,
  `HwndSource.CompositionTarget.BackgroundColor = Transparent`, a 170-alpha pink
  fill, and then one of the four paths below. Four variants: plain, `chrome`
  (WPF `WindowChrome`, `GlassFrameThickness=0`), `extend`
  (`DwmExtendFrameIntoClientArea` with -1 margins), `accent`
  (`SetWindowCompositionAttribute`, `ACCENT_ENABLE_ACRYLICBLURBEHIND`, tint
  `0x4D000000`).
- Behind the probe, a full-screen window painted in 45 px magenta stripes on white
  (`bench/white-backdrop.ps1`), so any blur would be unmistakable: sharp stripes
  would become a pink wash.

## Results

| Path | DWM return | What was on screen |
| --- | --- | --- |
| `DWMWA_SYSTEMBACKDROP_TYPE` = `DWMSBT_TRANSIENTWINDOW` | 0 (S_OK) | solid window, stripes not visible |
| + `DWMWA_USE_HOSTBACKDROPBRUSH` and `SetWindowPos(FRAMECHANGED)` | 0 | identical |
| + `DwmExtendFrameIntoClientArea(-1)` | 0 | identical (and black over the player's own alpha surfaces) |
| + WPF `WindowChrome` instead of plain | 0 | identical |
| `SetWindowCompositionAttribute(ACCENT_ENABLE_ACRYLICBLURBEHIND)` | 1 (TRUE) | identical |

The stripes never appeared through the window in any variant, and the pixel under
the middle of the probe read as the probe's own fill over black (`147,27,80`) for
the accent policy. The system-backdrop rows are the odd ones: re-measured, they do
composite, and the middle reads `228,108,161` (Mica) and `217,97,150` (acrylic),
i.e. a flat wallpaper-derived surface with no stripes in it - a backdrop, but not
the content behind the window. So the legacy accent policy paints nothing on this
build, and the system backdrop paints something that is not what the theme needs.

In the player itself the same three calls returned success (`frame 0x0,
backdrop 0x0, accent 1`) while the window showed only its own translucent
surfaces composited over black: the chrome read `8,12,15` where the theme's
`#0E1418` at 65 % over black gives `9,13,16`. That is the signature of a window
that is transparent to black, not to a backdrop.

## What ships instead

`Services/GlassBackdrop.cs` grabs the screen under the window with `BitBlt`, with
`SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` set for the length of the grab
so the player does not photograph itself, and takes it back immediately. The frame
is sampled down 1/24 (a 1280x820 window becomes 80x51 - logged as
`theme glass: backdrop 80x51 captured behind the window`), stretched back over the
window with `HighQuality` scaling and a 48-radius `BlurEffect`, and drawn under
every row. The theme's own surfaces provide the tint: Frost Glass runs
`#73101418` on the window, `#4D111A20` on the title bar and `#5913181D` on the
picture area, plus one fixed 55 % veil in XAML.

Cost and behaviour:

- One BitBlt plus one transform per capture, refreshed on activation, on move and
  on resize, throttled to 250 ms: measured as no visible cost, and nothing runs
  while the player is idle on screen.
- The picture is a snapshot, so what shows through is what was behind the window
  when it was last activated or moved. That is enough for chrome that never covers
  the film - the video is a child HWND that the glass cannot sit over - and it is
  the only way to get a blur here.
- Verified live in `dev` with the GTA VI-adjacent stripes harness behind the
  window: the whole window reads as a soft pink wash with the stripes gone
  (`bench/frost-stripes.png`), and with a film playing the chrome keeps the wash
  while the picture fills the middle.
