# Cold-start cost of the sidebar's XAML, before and after it moved to SidebarView

**Measured:** 2026-11-24, on the user's desktop (Ryzen 9 7950X3D, 3840×2160 at
150 %, `%LOCALAPPDATA%\SavitarPlayer\app.log`, `timing:` lines written by
`StartupTrace`).
**Shipped by:** 0.50.37.

## The question

`MainWindow.xaml` was 1551 lines and 588 named elements; the sidebar flyout was
260 of those elements (44 %), 688 lines. Parsing the window's XAML cost about
240 ms of a 359 ms `xaml loaded` mark. Moving the sidebar into its own
`UserControl`, built the first time it is needed, should take most of that off
the startup path — that was the estimate.

## The numbers

Times are milliseconds into the process, from `timing:` lines. `0.50.36` is the
single cold run recorded earlier the same day; `0.50.37` is three consecutive
cold launches after the split.

| Mark | 0.50.36 | 0.50.37 run 1 | run 2 | run 3 | mean 0.50.37 |
|---|---|---|---|---|---|
| `xaml loaded` | 359 | 336 | 337 | 342 | 338 |
| `settings loaded` | 391 | 367 | 368 | 389 | 375 |
| `window loaded` | 484 | 462 | 461 | 467 | 463 |
| `main window shown` | 527 | 508 | 493 | 498 | 500 |
| `sidebar built` | — (in the window's parse) | — | 24 ms at 2253 | — | 19–24 ms |

- **The window's XAML parse fell by 21 ms** (359 → 338 mean), not the ~100 ms the
  element count suggested. The sidebar is 44 % of the elements but only about
  6 % of the parse: the expensive part of `MainWindow.xaml` is its styles and
  control templates, not its element tree, and the sidebar's own tree is mostly
  plain layout against styles defined elsewhere.
- **The window appears 27 ms earlier** (527 → 500 mean, −5.1 %).
- **The sidebar costs 19–24 ms to build** when it is first needed, measured at
  7.3 s in the launch where nothing touched it until the flyout was opened by
  hand, and at 2.25 s in one run where a background card refresh (the audio
  track list after startup) reached it first. Both are after the window is on
  screen, which is the point of the split.
- The smoke run, which builds the sidebar to check its cards, shows the pairing
  directly: `sidebar built (19 ms) - 420 ms into app` against `main window
  shown - 391 ms`.

## What was actually shipped

- `SidebarView.xaml` (688 lines) + `SidebarView.xaml.cs`: the sidebar tree, with
  its 24 XAML interactions re-raised as events. `MainWindow.CreateSidebar`
  builds it, places it in the flyout popup and subscribes once; the smoke run
  asserts every declared event has a handler.
- The window-local styles (`RecentItemStyle`, `InfoLabelStyle`, `InfoValueStyle`,
  `MenuButtonStyle`, `MenuOptionStyle`, `ModeOptionStyle`,
  `FullscreenButtonStyle`, `SidebarTabStyle`, `PhotoNavStyle`) moved to
  `App.xaml`, which is what lets a second XAML file use them at all.
- The two copies of the gradient button template (the idle screen's **Open a
  file**, the sidebar's **Open File**) became one `AccentButtonStyle`.
- The refresh paths that run before the flyout exists skip it
  (`UpdateUpscaleStatus`, `UpdateFramegenUi`, `UpdateMediaInfoUi`,
  `PopulateRecentFiles`, `BuildEqUi`, the sidebar half of `ApplySettingsToUi`,
  and the sidebar reads in `SaveSettings`); `CreateSidebar` replays
  `BuildEqUi` → `ApplySettingsToUi` → `PopulateRecentFiles` → `UpdateMediaInfoUi`
  once it does, so the cards are correct the first time they are seen — verified
  live: the flyout opened for the first time showed the remembered sharpness
  (100), the checked upscaling switch and the three recent files.

## What this does not promise

The ~27 ms is the whole gain, and it is bounded by how little time the sidebar
tree actually took to parse. There is no second lever of this size in
`MainWindow.xaml`: the remaining 328 elements cost the other 94 % of its parse.
