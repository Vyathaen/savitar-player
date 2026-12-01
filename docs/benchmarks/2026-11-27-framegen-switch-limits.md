# Leaving the torch engine, a superseded click, and what a fully suspended mpv does

2026-11-27. Three live runs on `dev` (tree, no version bump) against
`D:\Downloads\A.Working.Man.2025.2160p.AMZN.WEB-DL.DDP5.1.Atmos.H.265-BYNDR.mkv`
(RX 7900 XTX, 144 Hz, Quality resolves to the ROCm 10.2 pack). These are the
numbers behind the four fixes for the tester's 0.60.78 report
(`2026-11-27-tester-quality-resync-and-cuda-crash.md` section 4).

## 1. Entering the pack stays live

Off -> Quality, one click:

```
16:48:51.071 frame generation mode: Advanced
16:48:52.689 framegen apply: Advanced vf written in 1374 ms · off the UI thread
16:48:53.607 framegen resume: Advanced ready after 2293 ms
16:48:53.607 framegen live: Advanced · target 47.95 fps · scale 0.65 · engine ROCm 10.2
```

No `ui stall` line anywhere in the run.

## 2. Leaving the pack restarts mpv

Quality (ROCm live) -> Performance, one click:

```
16:49:11.003 frame generation mode: SvpFlow
16:49:11.251 frame engine: leaving ROCm 10.2 - restarting mpv instead of rewriting the live filter
16:49:12.546 restart plan: source=23.976 display=47.952 sync=3 mode=SvpFlow note=none
16:49:13.593 timing: playback started - 61230 ms into app, 61340 ms into process
```

2.3 s from the click to a playing film, against 10 s of timed-out `vf` write
plus up to 30 s of unpause retries on the tester's machine.

## 3. A second click supersedes the first instead of queueing

Quality, then Off 0.7 s later, while the Quality write is still in mpv:

```
16:51:59.333 frame generation mode: Advanced
16:52:00.037 frame generation mode: Off
16:52:01.128 framegen apply: Advanced vf written in 1531 ms · off the UI thread
16:52:01.129 framegen apply: Advanced landed, superseded by a newer switch
16:52:01.814 frame engine: leaving ROCm 10.2 - restarting mpv instead of rewriting the live filter
16:52:05.549 restart plan: source=23.976 display=144 sync=1 mode=Off note=none
16:52:06.001 timing: playback started - 36600 ms into app
```

3.7 s from the first click to an Off picture, with a third of that a restart.
The 52 s case in the tester's log (15:15:43 -> 15:16:35) was the same two
clicks; it no longer runs two applies and four 10 s unpause timeouts in series.

The engine decision is taken **after** the apply lock, not before it: the
running engine at the time of the second click is the one the first click is
about to install, so checking earlier read "Off" and would have written Off
against a live ROCm pack - the wedge this change exists to avoid.

## 4. A fully suspended mpv froze the whole app, and the cause was the child resize

For the timeout-escalation branch, `NtSuspendProcess` was used on the playback
`mpv.exe` (the closest stand-in for the tester's wedged playloop), then Quality
was clicked:

```
16:55:11.237 frame generation mode: Advanced
   (no further log line for 99 s; Get-Process reports Responding=False)
16:56:50.085 framegen apply: Advanced vf written in 1398 ms · off the UI thread   <- mpv resumed here
16:56:50.940 framegen resume: Advanced ready after 2253 ms
```

Not the pipe write, and not the apply: the apply logged nothing and then
finished in 1.4 s once mpv answered. The `ui stall` line that arrives after a resume
names the block - `mpv child resize: 97406.7 ms`, i.e. `SetWindowPos` on mpv's
child window, sent from the UI thread and answered only when mpv's message loop
runs again.

Three attempts were measured on the same suspension:

| attempt | child resize | UI stall |
|---|---|---|
| `SetWindowPos` on the UI thread (0.60.79) | 97 406.7 ms | 97 457 ms |
| `SWP_ASYNCWINDOWPOS` | 47 098.3 ms | still frozen |
| resize worker, UI thread not blocked | 121 699.7 ms (worker) | **121 900 ms** |

The third row is the important one: moving the call off the UI thread does not
help, because a blocked send into another process holds the window manager's
lock, and this window's own painting waits on it. The freeze followed the send,
not the thread it was made from.

The fix is to never make that send while mpv is not answering. `MpvClient`
reports `IsResponsive` (no command outstanding longer than 2 s), and
`MpvVideoHost.CanResizeChild` skips the resize while it is false; the 1 Hz
performance tick asks again, and the host sends only when the size differs from
the last one it sent. The child keeps its old size while mpv is wedged - its
picture is frozen anyway - and is moved as soon as mpv answers.

Measured with the perf tick in place and mpv suspended for 60 s:

```
17:13:33.457 sidebar popup: opened 34 ms after the click
17:13:33.679 sidebar column: ramp done in 222 ms, 16 steps, worst 27 ms ·
             writes 0.0 ms/step · mpv refit 0.0 ms in 0 calls · rest 13.8 ms/step
```

The same click froze the window for 121 s before the gate. `Responding` stayed
True throughout, no `ui stall` line was written, and the window kept repainting.

## 5. The click logged nothing for 100 s: the gate re-opened on its own

Clicking Off with mpv still suspended wrote no `frame generation mode:` line and
no restart plan for the next 100 s. It was the same freeze coming back, not a
missing log: the gate read the *pending command set*, and a timed-out command is
removed from it, so a few seconds after the last timeout the set was empty again
and `IsResponsive` said yes. The 1 Hz retry then sent the child resize into the
still-hung player and the window stopped drawing again - the same 121 s block by
a different route.

Two bounds were added:

- `_wedged` in `MpvClient` is set when a command passes the 2 s grace or a reply
  times out, and cleared **only** by a line arriving from mpv - a reply, an
  event, a property change. An empty pending set no longer counts as proof of
  life.
- `WriteLineAsync` into the pipe is bounded at 2 s. A full pipe that mpv never
  drains used to pin the writing thread and `_writeLock` indefinitely; now the
  command fails with `Timed out writing a command to mpv` and marks the player
  wedged.

`MpvVideoHost` also logs the hold once per episode:
`mpv child resize: held, mpv is not answering`.

The same test again - mpv suspended, sidebar opened, 35 s of silence, then Off:

```
17:21:41.344 mpv child resize: held, mpv is not answering
17:22:12.720 ui stall: 719 ms during playback      <- watchdog only, the window kept taking input
17:23:09.739 frame generation mode: Off
17:23:10.035 frame engine: leaving ROCm 10.2 - restarting mpv instead of rewriting the live filter
17:23:10.037 restart: at 30.656s paused=False at-end=False -> playing
17:23:10.945 mpv exited with code -1 (stopping=True)
17:23:11.002 restart plan: source=23.976 display=144 sync=1 mode=Off note=none
17:23:11.502 timing: playback started
```

1.76 s from the click to a playing picture, with the suspended process killed,
and the window answered input throughout. That is the escalation ending a real
wedge, not a slow mpv, for the first time.

Left over: `ui stall` lines of 700-900 ms every 10-20 s while mpv is suspended.
The window is usable at that size, but something on the UI thread still waits
sub-second on the hung process, and it is not the resize (that one is held).

## Not measured

- A real CUDA wedge on the tester's 3070 Ti under these four changes.
- The 8-15 s switch-back the tester reported, on their machine.
