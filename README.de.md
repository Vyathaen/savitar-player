# Savitar Player

[English](README.md) · [Deutsch](README.de.md) · [Español](README.es.md) ·
[Português (Brasil)](README.pt-BR.md) · [Русский](README.ru.md) · [简体中文](README.zh-CN.md)

**Ein Videoplayer für Windows, gebaut für das Bild.** Kostenlos, kein Konto, keine Telemetrie, kein
Verkaufsdruck — jede Funktion steht jedem offen, auf Windows 10 und 11, x64.

Savitar Player macht das, was die meisten Player einem zweiten Programm überlassen — gleichzeitig und
während der Film weiterläuft:

- **Flüssige Bewegung** — Frames werden in Echtzeit erzeugt, damit sich ein Film mit 24 fps so klar
  bewegt wie mit höherer Bildrate, ohne den typischen Seifenopern-Look.
- **Schärferes, saubereres Bild** — Skalierung, Debanding und Dithering dort, wo sie helfen, in der
  Auflösung des Films statt in einem Kompromiss, den der Player für dich wählt.
- **HDR, das zum eigenen Bildschirm passt** — Helligkeit und Schwarzwert kommen vom Monitor und werden
  mit Referenzrampen und Live-Anzeige kalibriert, damit Spitzlichter dort landen, wo sie sollen, und
  nicht dort, wo eine Voreinstellung rät.
- **Ton, der zum Raum passt** — ein Equalizer pro Lautsprecher, Night Mode und Surround, heruntermixt
  über einen gemessenen kopfbezogenen Filter.
- **Untertitel ohne Sucherei** — automatische Untertitel, an den gesprochenen Wörtern getaktet, und
  Übersetzung in deine Sprache, wenn ein Film keine lesbare Spur hat.
- **Gemeinsam schauen** — eine Watch Party über das eigene Netzwerk: beide Räume sehen denselben Frame
  und hören denselben Moment.
- **Export** — Clips und Standbilder direkt aus dem Player, hardwarebeschleunigt, wo deine GPU es
  anbietet.

Und er sagt dir die Wahrheit darüber, was er tut: ein Live-Zähler für verworfene Frames mit genau
einem konkreten Vorschlag, wenn das Bild nicht mitkommt, eine Fehlermeldung, die Build und Log
mitschickt — Dateinamen vorher entfernt — und keinerlei Analyse.

![Savitar Player spielt einen Film mit geöffneter Seitenleiste](https://savitar-player.pages.dev/assets/player-main.jpg)

![Trim-Modus in Savitar Player](https://savitar-player.pages.dev/assets/player-trim.jpg)

## Download

Dieses Repository ist die Downloadseite des Players, nicht sein Quellcode: Es enthält die Releases
und die Notizen, der Code des Players wird hier nicht veröffentlicht.

Hol dir das Setup oder die portable Zip aus dem **[neuesten Release](../../releases/latest)**. Beide
stehen mit ihrer Größe dort, und ihre SHA-256 steht in `SHA256SUMS.txt` im selben Release — damit
prüfst du genau, was du geladen hast (`sha256sum -c SHA256SUMS.txt`). Dieselben Dateien, die
Versionshinweise zu jedem Beta und eine Galerie von Standbildern gibt es auf der Website,
**<https://savitar-player.pages.dev>**.

[**Discord**](https://discord.gg/g5HzuXYPAs) für Hilfe, Release-Meldungen und Filmgespräche ·
[**Ko-fi**](https://ko-fi.com/savitarmedia), wenn du ein Trinkgeld dalassen willst — es kauft nichts,
wird aber geschätzt.

- **Setup** — braucht kein Administratorkennwort, installiert für den aktuellen Benutzer und bietet
  *Install for all users* an, wenn es lieber nach Program Files soll.
- **Portable Zip** — irgendwo entpacken und `SavitarPlayer.exe` starten. Nichts zu installieren.

Der Download ist noch nicht signiert, deshalb warnt Windows SmartScreen beim ersten Mal. Prüf den Hash
gegen den veröffentlichten und du weißt genau, was du hast.

## Download prüfen

Der Download ist noch nicht mit einem Zertifikat signiert, deshalb warnt Windows SmartScreen beim
ersten Start. Prüfe die Datei vorher selbst:

1. Lade `SHA256SUMS.txt` aus demselben Release wie die Datei herunter.
2. Führe in PowerShell `Get-FileHash .\SavitarPlayer-<version>-setup.exe -Algorithm SHA256` aus (bei
   der Zip den Zip-Namen) und vergleiche das Ergebnis mit der passenden Zeile in `SHA256SUMS.txt`.
3. Für eine zweite Meinung kannst du die Datei bei [VirusTotal](https://www.virustotal.com/) hochladen.
   Ein neuer, unsignierter Build bekommt dort oft ein bis drei Warnungen von Scannern, die jede
   unsignierte Datei melden; der passende SHA-256-Wert beweist, dass du die Datei hast, die wir
   veröffentlicht haben.

## Was im Ordner liegt

Die portable Zip entpackt sich zur ganzen Welt des Players. `SHA256SUMS.txt` darin enthält die
SHA-256 jeder Datei, sodass sich jede einzelne Datei für sich prüfen lässt.

| Datei oder Ordner | Was es ist |
|---|---|
| `SavitarPlayer.exe` | Der Player. Sonst muss nichts von Hand gestartet werden. |
| `mpv\` | Die Wiedergabe-Engine, mit eigenem `mpv.com` für einen Konsolenstart und ihrer Konfiguration. |
| `vapoursynth\` | Die Skript-Laufzeit, in der die Bildfilter und die Frame-Erzeugung geschrieben sind. |
| `ffmpeg\` | Wird für den Export von Clips und Standbildern gebraucht und um die Tonspur für die Wellenform zu lesen. |
| `asr\` | Die Spracherkennung für automatische Untertitel. |
| `translate\` | Der Übersetzungs-Worker, wenn ein Film keine lesbaren Untertitel hat. |
| `licenses\`, `NOTICE.txt`, `LICENSE.txt` | Jede mitgelieferte Komponente mit Lizenz und Quelle, und die Bedingungen des Players. |
| `packages\` | Entsteht, wenn der Player ein Compute-Paket, Sprachmodell oder Übersetzungsmodell lädt. Vorher nicht vorhanden und nie Teil der Zip. |
| `SHA256SUMS.txt` | Die SHA-256 jeder Datei im Paket. |
| `frame-generation.vpy` | Wird neben mpv geschrieben, solange ein erzeugtes Bild läuft, und danach entfernt. Nicht mitgeliefert. |

Einstellungen, Log und geladene Pakete liegen für jede Kopie in `%LOCALAPPDATA%\SavitarPlayer\`, damit
portable Zip und installierte Kopie dieselben Einstellungen nutzen.

## Was dein PC braucht

- Windows 11 oder Windows 10 64-Bit ab Version 1607. Nur x64.
- Eine GPU mit DirectX-11-Unterstützung und aktuellem Treiber.
- 8 GB Arbeitsspeicher.
- Etwa 700 MB freien Speicherplatz.

Sonst ist nichts nötig: Die .NET-Laufzeit und die Visual-C++-Laufzeit, die sie verwendet, liegen im Ordner des Players. Du musst also kein .NET herunterladen und kein Redistributable installieren.

Die schwereren Bildfunktionen sind optional und schalten sich nie selbst ein: Frame-Erzeugung läuft
auf jeder Vulkan-1.2-Karte, und das alternative Compute-Paket dafür lädt der Player auf Wunsch selbst
herunter. Automatische Untertitel und Übersetzung sind ein eigenes Paket, ebenfalls nur auf Anfrage.

## Wenn etwas schiefgeht

- **Windows meldet, es habe deinen PC geschützt.** Der Download ist noch nicht signiert. Wähle *Weitere
  Informationen* → *Trotzdem ausführen*, oder nimm die portable Zip. Der Hash-Vergleich mit
  `SHA256SUMS.txt` sagt dir mehr als die Warnung.
- **Das Setup lehnt `C:\Program Files` ab.** Dieser Ordner braucht die Installation für alle Benutzer.
  Geh auf der Kontoseite zurück und wähle *Install for all users*; Windows fragt einmal nach
  Berechtigung und der Player landet in `C:\Program Files\SavitarPlayer`.
- **Ein Paket ist nach `%LOCALAPPDATA%\SavitarPlayer\packages\compute-pack` gewandert statt neben den
  Player.** Das ist richtig so und kein Streuner: Eine Program-Files-Installation ist für einen
  Standardbenutzer schreibgeschützt, also legt der Player seine Pakete dort ab, wo er schreiben darf.
  Die Quality-Karte nennt den gefundenen Ordner.
- **Ein Film öffnet, aber es läuft nichts.** Öffne Einstellungen → ABOUT und drück *Report a bug*: Das
  schickt Build, Log und `diagnostics.txt` mit, Dateinamen vorher entfernt. Dieselben Dateien liegen in
  `%LOCALAPPDATA%\SavitarPlayer\` (`app.log`, `diagnostics.txt`, `dumps\` für einen mpv-Absturz).
- **Eine zweite Kopie des Players.** Zwei Fenster können gleichzeitig verschiedene Filme öffnen; die
  Einstellung ist Einstellungen → PLAYBACK → *Open multiple instances*.
- **Smooth Motion tut nichts.** Frame-Erzeugung braucht eine Vulkan-1.2-Karte; der Zähler unter dem
  Bild sagt, was die Maschine tut, und die Quality-Karte sagt, ob ein Generator läuft.
- **Start direkt aus der Zip.** Entpacke sie vorher und starte aus einem eigenen Ordner: ein Player,
  der aus dem Archiv heraus läuft, kann die Dateien nicht schreiben, die er neben sich braucht.
- **Neu anfangen.** Einstellungen → RESET → *Reset to defaults & clear data* stellt eine frische Installation wieder her und entfernt Logs, Caches und heruntergeladene Pakete; *Delete compute pack* entfernt nur das Compute-Paket. Das Löschen von `%LOCALAPPDATA%\SavitarPlayer\` erledigt dasselbe von Hand; das installierte Programm bleibt bis zur Deinstallation unberührt.

## Support

- **Fehlerberichte:** [der Reports-Tracker](../../../savitar-player-reports/issues)
- **Issues in diesem Repository sind geschlossen.** Es enthält nur Releases; nutze den Reports-Tracker oben oder den Knopf im Player.
- **Der eigene Report-a-bug-Knopf im Player** schickt Build und Log mit, deine Dateinamen vorher
  entfernt, und nichts über dich verlässt den Rechner.

## Lizenz

Jede Funktion frei nutzbar; nichts wird verkauft. Die vollständigen Bedingungen — `LICENSE.txt`,
Version 5 — liegen neben `SavitarPlayer.exe` und sind unter Einstellungen → ABOUT lesbar.
