# Alpha unversioned — 2026-11-15

2026-11-15 (decode toggle): added a **HW/SW** button at the start of the playback-bar's right-hand group. It flips `AppSettings.HardwareDecoding` (saved), which is passed to mpv as `--hwdec=auto-safe` vs `--hwdec=no`, and reopens the current file at its position because the decoder is fixed at process start. The button shows `HW` in accent colour or `SW` in dim grey with matching tooltips. README documents the control, the setting and the troubleshooting path.
