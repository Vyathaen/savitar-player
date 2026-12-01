# libmpv port: scope, breakage, effort

*Assessment, 2026-11-25. Nothing was changed; this is what a port would cost and
what it would take down with it. Every number below was counted in this tree.*

The question: could the player link libmpv instead of launching `mpv.exe` and
talking to it over a named-pipe JSON IPC? The short answer is that the mechanical
part (options, properties, commands) is a few weeks of careful but unsurprising
work, and the part that matters - process isolation for a crash-prone RIFE
chain, the kill-a-hung-engine close path, and the GPL boundary - is exactly what
the port deletes. `NOTICE.txt` line 22 states the current arrangement as a
product fact: *"mpv is a separate program, bundled unmodified and launched as a
child process."*

## What the boundary is doing today

`Services/MpvClient.cs` (1,204 lines) is not a wrapper around an API; it is an
IPC client. It owns a child process, a pipe, a request/reply map, a write lock
with a 2 s bound, a reader task, a 10 s command timeout, and a stop path that
asks `quit`, waits 400 ms + 900 ms, then kills the tree. Everything else in the
app speaks eight methods (`CommandAsync`, `SendCommandAsync`, `GetPropertyAsync`
plus the typed getters, `SetPropertyAsync`, `ObserveProperty*Async`,
`LoadFileAsync`, `StartAsync`/`StopAsync`). 72 call sites in
`MainWindow.xaml.cs`, and one file (`UpscaleShaderService.cs`) that takes the
client as a parameter.

What the process buys, and each one is load-bearing:

- **A crash is an event, not an app death.** `ProcessExited` + `CrashDumpService`
  (WER `LocalDumps\mpv.exe`, mini dump, `dumps\crash-<time>-0x<code>.txt` with the
  generation settings, the exact `frame-generation.vpy`, mpv's last 60 lines and
  the log tail). The bundled RIFE path - a Vulkan plugin or a PyTorch pack, both
  driving a 4K interpolation chain - is the component most likely to fault.
- **A hang can be killed.** `ShutdownProcessTree` is what makes the close
  watchdog work: when an open is still holding the lifecycle lock after 1.5 s,
  the window kills mpv and the open unwinds at once. An in-process renderer
  cannot be killed; `mpv_destroy` can block on the same shader compile or the
  same blocked device.
- **Start-up order and env are per-child.** `VSSCRIPT_PATH` and a `PATH`
  prepended with the VapourSynth runtime are set on the child only.
- **A fresh instance is cheap** - the mode switch restarts mpv rather than
  reconfiguring a live filter chain.

## API equivalents, by surface

### Launch options: 87 option strings

All of them have a one-to-one equivalent in `mpv_set_option_string` before
`mpv_initialize`. The work is bookkeeping and error checking, not design:

- **Window / VO:** `--wid` (embedding still works in libmpv, so
  `Controls/MpvVideoHost.cs` and its `HwndHost` survive), `--vo=gpu-next`,
  `--gpu-api=d3d11`, `--force-window`, `--no-border`, `--ontop`,
  `--fullscreen`, `--no-window-dragging`.
- **Renderer:** `--gpu-shader-cache(-dir)`, `--dither=fruit`, `--scale`,
  `--cscale`, `--dscale=lanczos`, `--tscale=mitchell`, `--display-fps-override`,
  and the whole HDR block (`--tone-mapping`, `-param`, `--target-peak`,
  `--target-contrast`, `--target-trc`, `--target-prim`, `--target-gamut`,
  `--hdr-compute-peak`, `--hdr-reference-white`, `--gamut-mapping-mode`,
  `--icc-profile*`, `--target-colorspace-hint`; 15 strings across the NativeHdr
  and SDR branches).
- **Playback policy:** `--keep-open`, `--hr-seek`, `--hr-seek-framedrop`,
  `--video-sync=audio`, `--framedrop=vo`, `--autosync=0`, `--no-resume-playback`,
  `--save-position-on-quit=no`.
- **Audio:** `--audio-spdif`, `--audio-exclusive`, `--audio-device`,
  `--audio-client-name`, `--volume-max`.
- **Demux / cache (share):** `--cache`, `--demuxer-max-bytes`,
  `--demuxer-max-back-bytes`, `--cache-secs`, `--demuxer-readahead-secs`.
- **Filters:** `--vf=vapoursynth=...` (see below), `--af=lavfi=[...]`, `--deband*`
  (5 strings), `--sub-scale`, `--sub-auto`, `--sub-file-paths`,
  `--sub-codepage`.
- **Input:** `--input-default-bindings=no`, `--input-vo-keyboard=yes`,
  `--input-builtin-drag-and-drop=yes`, `--drag-and-drop=replace`.
- **Process/CLI-only, no library equivalent:** `--terminal=yes` (log goes to
  `mpv_request_log_messages` instead - strictly better),
  `--input-ipc-server` (gone by definition), `--msg-level=all=warn` (the log
  request level), `--title` (no window of its own with `wid`), and the two
  drag-and-drop flags, which are implemented by the mpv **frontend**, not the
  library: the WPF side would have to own dropping onto the video child window.

Two traps: an unknown option fails loudly today (`mpv.exe` prints and exits) but
`mpv_set_option_string` returns an error the first port will forget to check, so
a typo becomes a silent no-op; and `--hr-seek-framedrop=no` is not cosmetic - it
is what keeps the VapourSynth clock from running ahead of the sound, so it has to
survive the move byte for byte.

### Property writes: 36 distinct properties, 90 calls

`mpv_set_property` with an explicit format covers all of them, and
`mpv_command_string("set pause no")` covers the ones already written as strings.
The awkward ones are the lists and nodes:

- `glsl-shaders` (array of paths) - `MPV_FORMAT_NODE` array, or a
  `mpv_command("change-list", "glsl-shaders", ...)`.
- `af` (a lavfi graph string), `video-crop` (`"w:h:x:y"`), `sub-delay`,
  `audio-delay`, `scale-blur`, `sid`/`aid`, the HDR block again (15 properties
  are set live when the sidebar changes a mode) - all scalar, no design work.
- The `--vf` chain is **not** a property here: today the filter list is written
  once at launch, and every mode switch restarts mpv with a new script. Keeping
  that behaviour keeps the port simple; reconfiguring `vf` live would be new
  behaviour and new risk.

### Property reads: 11 observed, ~20 one-shot

Observed (`MainWindow` 2958): `time-pos`, `duration`, `pause`, `volume`, `speed`,
`mute`, `sub-visibility`, `eof-reached`, `hwdec-current`, `video-params`,
`cache-buffering-state`. `mpv_observe_property` needs a format per property, and
the event must be pumped from `mpv_wait_event` on a dedicated thread.

One-shot reads include sub-paths (`video-params/w`, `/h`, `/gamma`,
`/colormatrix`, `/colorlevels`, `/pixelformat`), which the C API resolves the same
way. The real work is the three node reads: `track-list` (3 places) and
`chapter-list` are parsed as **JSON** today. In-process they are `mpv_node`
trees, so either the parsers are rewritten against `mpv_node`, or a small
`mpv_node` → `System.Text.Json` bridge (≈100 lines, including the array/map
walk and format tags) keeps every existing parser untouched. The bridge is the
cheaper, lower-risk choice.

### Events: 5 kinds and one process event

`file-loaded`, `end-file` (with its reason), `property-change`, `client-message`,
`context-menu` (the right-click menu on the video), plus the process-exit event.
Each becomes an `mpv_event_id` in the wait loop; `end-file` loses its JSON shape
(`reason`, `playlist_entry_id`) and gains a struct. Also `MPV_EVENT_SHUTDOWN`
becomes the thing that replaces "the pipe closed" as the error that fails every
pending request.

### Seeks

Eight call sites, three shapes: `seek <x> absolute+exact`, `seek <pct>
absolute-percent+exact`, and relative `seek ±5` from keybinds. All are
`mpv_command` args verbatim; the exact-only policy, the resume-after-seek read
back and the timing probes are untouched. This is the one surface that ports with
no thought at all.

### Script hooks and keybinds

The app uses mpv as its own input bus: 25 `keybind` commands (`cycle pause`,
`add volume ±2`, `seek 10 absolute-percent+exact` … `script-message savitar-key
fullscreen/open/escape`), plus an `ignore` for every unassigned key in the
shortcut catalog, applying keys as they are remapped. mpv receives them because
`--input-vo-keyboard=yes` lets its input loop read the video child window; the
`script-message` loopback comes back as `client-message`.

Both `keybind` and `client-message` exist in the client API, so this survives -
**if** keyboard delivery to the embedded window does. That is the first thing to
verify in a spike, because if libmpv does not feed the child window's keys, all
25 bindings move into WPF's key handling: less code, but it changes when keys
work (video focus vs chrome focus) and it is the difference between a two-day and
a two-week input task.

## What breaks

### 1. The licence boundary (decide before effort)

libmpv is GPLv2+ *as a library*, with no LGPL build. Launching `mpv.exe` is the
classic separate-program arrangement; **linking** libmpv makes the player a
derivative work, so the player's source would have to be GPL. This is not a
paperwork detail: it changes what the product can be. If the answer is "no GPL",
the port stops here and the rest of this document is moot. `NOTICE.txt` and the
bundled `licenses\` would change in the same release.

### 2. No libmpv to ship today

`dist\mpv\` is BtbN's `mpv.exe` v0.42.0 (libplacebo 7.387, FFmpeg 2026-11-04),
and `dist` carries no `libmpv*.dll` at all. A port means owning a DLL that keeps
the Vulkan video-output path, libplacebo and its shader cache, the VapourSynth
**filter** (vsscript) - the whole point of Quality - and the generation
plugin/pack paths. The same upstream publishes a `mpv-dev` archive next to the
player build, so a DLL exists, but it is MinGW-built, its feature set has to be
verified against what `mpv.exe` can do here, and it has to be re-verified on
every mpv bump - which for this player has been frequent. Budget `dist` growth of
roughly 70-90 MB for the DLL and its support files.

### 3. The OSC

The OSC is on but deliberately invisible: `--osc=yes` with
`--script-opts=osc-visibility=never`, plus a defensive
`script-message osc-visibility never` at each of the three fullscreen
transitions. It
draws nothing and handles nothing the app uses. In libmpv it becomes a liability:
its Lua is a builtin script, it wants a window it owns for mouse input, and with
window-less rendering (`mpv_render_context`) it has nothing to attach to. The port
should delete it - the option, the three calls and the wrapper - which is why it
is listed as breakage rather than as work: it is the one piece of the current
setup that is pure dead weight and must not be carried over by reflex.

### 4. The VapourSynth chain

Today: the script is generated per launch and written **beside `mpv.exe`**
(`frame-generation.vpy`, so the filter spec can use a relative name and dodge the
drive-colon parsing), the child gets `VSSCRIPT_PATH` and a `PATH` head, and the
filter is `--vf=vapoursynth=file=…:buffered-frames=N:concurrent-frames=N`. Failure
cannot be seen any other way than by reading the child's output, so
`DrainAsync` scans stdout **and** stderr for four strings
(`Disabling filter vapoursynth`, `Creating filter 'vapoursynth' failed`,
`Script evaluation failed`, `Failed to initialize VapourSynth`) and raises an
event - mpv keeps the filter listed as "disabled" and never fails the file.

In-process: the filter still runs (same runtime, same script), but

- env can only be set **process-wide** (`VSSCRIPT_PATH`, `PATH`), which is a
  side effect on the translator's Python too - it already shares this runtime, so
  this is survivable but must be checked;
- the script can no longer sit next to `mpv.exe`; it moves to `%LOCALAPPDATA%`,
  and the relative-name trick goes with it;
- failure detection gets **better**: `mpv_request_log_messages("warn")` delivers
  the same lines as log events with subsystem tags, no `--terminal`, no
  dual-stream scrape;
- and the fault becomes fatal to the player. A RIFE/Vulkan access violation, a
  torch pack that dies in `vkCreateDevice`, a shader compile that hangs: today
  mpv.exe dies or is killed, the app survives and reports it; in-process the
  player dies with it. That is the single largest regression in the whole idea,
  and it is not fixable by porting harder - the fix is a separate process, which
  is where we started.

### 5. The two extra processes actually go away

Small, real wins: the probe instance (`--vo=null --ao=null`) becomes a second
handle in-process, and the Audio tab's throwaway `mpv.exe --audio-device=help`
becomes the documented `audio-device-list` property (`MPV_FORMAT_NODE` array of
`name`/`description`), which is what mpv's manual says is there *"mostly for use
with the client API"*. Both are processes the last audit counted; in a port they
stop being processes.

### 6. Everything else that leans on the process

- `mpv.log` is a mirror of the child's stdout/stderr with `[stdout]`/`[stderr]`
  prefixes; log events change its shape, and `diagnostics.txt` samples it.
- Crash dumps, `LastExitCode`, `ProcessExited`, the "mpv exited before its IPC
  pipe became available" start-up failure, the 12 s pipe-connect deadline: all of
  it is process plumbing to be rewritten or dropped.
- The 2 s write-lock bound and 10 s reply timeout exist because a pipe write can
  block. `mpv_command` is synchronous and can block the caller; `mpv_command_async`
  plus `MPV_EVENT_COMMAND_REPLY` is the equivalent, and the timeouts have to be
  written again on top of it.
- `--wid` embedding keeps `MpvVideoHost` intact. The alternative - render into a
  D3D11 swapchain with `mpv_render_context` and present through WPF - would give
  better composition and lose the child-HWND quirks, and is a separate
  multi-week project that should not be smuggled into this one.

## Effort

One developer who already knows this codebase, working days, including the
verification this repo demands (both gates, plus live playback on 4K60, HDR, a DV
file, a share and an export):

| Work | Days |
|---|---|
| P/Invoke bindings: ~60 functions, structs, callbacks, `mpv_node` marshalling | 4-6 |
| Event loop, property observation with formats, typed getters, node→JSON bridge | 3-5 |
| 87 launch options migrated, init-only split, error checking, shim for the CLI-only ones | 2-3 |
| 90 property writes + 8 seek sites + `keybind` table rewired | 2-3 |
| VapourSynth runtime env, script path, log-based failure path | 2-4 |
| HDR / deband / shader live toggles re-verified against the measured values | 2-3 |
| Embedding, keyboard delivery, OSC removal, drag-and-drop ownership | 2-4 |
| Crash/hang story rebuilt (dumps, restart, close watchdog) | 3-5 |
| Regression matrix: gates + live playback + ASR + share + exports | 5-8 |
| Build and packaging: reproducible libmpv with Vulkan + VapourSynth, NOTICE/licences, `dist` growth | 3-5 |

**Total 28-46 working days (5.5-9 weeks), ±40 %.** The tail risk is the build:
producing a libmpv that behaves like BtbN's `mpv.exe` on the Vulkan RIFE plugin
and the torch pack could add one to two weeks on its own, and is the part that
can sink the project rather than delay it.

Cheaper things that get most of the value without a port, if the concern is the
IPC layer rather than the process: none of the pipe's costs are measurable in
playback (the last measurements put `seek ready` at 1.1-1.2 s in a generating
mode, dominated by the VapourSynth refill), the helper-process audit is closed,
and the two "extra" processes are already short-lived or gone.

## Recommendation

Do not port. The mechanical surface (87 options, 36 properties, 8 seek sites, 25
keybinds) is tractable and even pleasant. What the port buys is a typed API, log
events instead of stdout scraping, and two fewer transient processes. What it
costs is the GPL boundary, the ability to survive and report a RIFE or Vulkan
fault, and the ability to kill a hung engine during close - three things this
player has already needed in production. If a libmpv future is ever wanted, the
honest first step is the licence decision, then a two-day spike that answers one
question: does an embedded libmpv still deliver keys from its child window to its
own input loop?

*Decided 2026-11-25: not porting. The assessment stays here as the record of
what a port would cost if the constraints ever change (a GPL release, or a
non-fatal way to host the RIFE chain).*
