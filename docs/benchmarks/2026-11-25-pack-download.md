# Subtitles pack download: one stream against six

Measured 2026-11-25 on the Ryzen 7 7700X / RX 7900 XTX machine, reading the
project's own public release (`Vyathaen/rife-torch-pack`, tag `pack-2026-11-25`)
over the house connection. Both figures come from the player's own progress
reports, not from a separate speed test.

| Archive | Transfer | Time | Rate |
| --- | --- | --- | --- |
| 141 MB model, single stream (0.52.x code) | 1 connection | ~32 s | **4.4 MB/s** |
| `subtitles-pack.zip`, 1,934,677,340 B | 6 ranged connections | 470 MB in 8 s; whole pack installed in < 60 s | **~58 MB/s** |

The 4.4 MB/s reading is what made the old 590 MB translator feel broken; the same
line moved 1.8 GB in under a minute once `PackDownload` opened six ranges. The
pack was hashed against its pin, unpacked into `packages\asr\models` (4 files) and
`packages\translate\model` (7 files), and the staging archive was deleted.

The first build's readout was wrong in the other direction: it printed
`887139 bytes/s` while the transfer ran at ~58 MB/s, because it divided the bytes
since the previous report by the time since the download started. Sampling over
the last second (0.53.0) fixed it.

One run, one machine, one host: this is a comparison of connection counts on the
same line, not a network benchmark.

## 0.54.0: the 758 MB pack, and a cancel

The pack was rebuilt with only base.en, so the numbers above are historical. On the
same machine and line:

| Archive | Transfer | Time | Rate |
| --- | --- | --- | --- |
| `subtitles-pack.zip`, 795,316,855 B (base.en + translator) | 6 ranged connections | 316 MB in ~5 s, whole pack installed in ~12 s | **60.9-63.4 MB/s** |

Cancelling was measured too: the button stops the transfer at 155 MB of 758 MB
(20 %) and at 316 MB (42 %), leaves no `.part` and no files behind
(`packages\subtitles` is an empty folder), and turning speech Off mid-transfer
cancels the same way — the app log records `subtitles pack: download cancelled by
the user` in both cases.
