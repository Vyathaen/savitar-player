# Alpha unversioned — 2026-11-15

2026-11-15 (audio follows the generated rate): mpv now gets `--audio-delay=0` and `--autosync=0`, and `StartPlaybackAsync` schedules `VerifyAudioSyncAsync`, which reads `avsync` 1.2 s after every open/restart and, if it exceeds 40 ms, re-seeks once to the audio position to reset both clocks (`_playbackGeneration` guards against acting on a replaced mpv). Each check and repair is logged to `app.log`. Audio is never resampled or delayed to follow the FPS or Resolution slider.
