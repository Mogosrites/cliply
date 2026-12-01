# Cliply – Instant Replay für Windows

Cliply puffert laufend die letzten Sekunden deines Bildschirms (inkl. Ton) und speichert sie auf Knopfdruck
als MP4 – rückwirkend, ohne vorher eine Aufnahme starten zu müssen. Die Aufnahme läuft beim Speichern weiter.

* Bildschirmaufnahme per **DXGI Desktop Duplication** (rahmenlos, Windows 10 + 11) oder **Windows Graphics Capture** (Fenster)
* Hardware-Encoding: **AMD AMF**, **NVIDIA NVENC**, **Intel Quick Sync**, **Media Foundation**, Fallback **x264/x265**
* Echter Ringbuffer aus kodierten Paketen – begrenzter RAM-Verbrauch, kein Neustart beim Speichern
* Systemaudio + Mikrofon (optional separate Spuren), Lippensynchron über gemeinsame QPC-Zeitbasis
* Clip-Bibliothek mit Vorschaubildern, Suche, Spielfilter, Player, Umbenennen, Löschen (Papierkorb)
* Globale Hotkeys, Tray-Betrieb, Autostart
* **Sprachbefehl**: „Clip that“ (oder eigene Befehle wie „Fussball“) ins Mikrofon sagen → Clip wird gespeichert – offline, lokal,
  auch mitten im Spiel-Gespräch (löst ca. 0,5 s nach dem Befehl aus, ohne dass man eine Pause machen muss)
* **Stream-Deck-Plugin** mit Tasten für Clip, Pause, Clip-Länge, Sprachbefehl und Aufnahme inkl. Statusanzeige
* **Updates direkt in der App** – signiert geprüft, mit automatischer Rückkehr zur alten Version, falls die neue nicht startet

**Download:** [neuste Version](https://github.com/Mogosrites/cliply/releases/latest) → `Cliply-Setup-<Version>.exe`

---

## Installation

1. `Cliply-Setup-<Version>.exe` von der [Release-Seite](https://github.com/Mogosrites/cliply/releases/latest)
   herunterladen und ausführen. Eine ältere Version wird dabei aktualisiert; Einstellungen und Clips bleiben erhalten,
   „Mit Windows starten“ und die Desktop-Verknüpfung sind wie bisher vorausgewählt.
2. Installationsordner und Optionen bestätigen → **Installieren**.

* Keine Administratorrechte nötig – Installation nach `%LOCALAPPDATA%\Programs\Cliply`.
* **Nichts muss vorinstalliert werden**: .NET, Windows App SDK und FFmpeg sind im Paket enthalten.
* Erscheint ein SmartScreen-Hinweis („Der Computer wurde durch Windows geschützt“), weil die Datei nicht
  signiert ist: **Weitere Informationen → Trotzdem ausführen**.
* Danach kommen neue Versionen über die App (siehe [Updates](#updates)) – kein erneutes Herunterladen nötig.

Beim ersten Start prüft Cliply automatisch alle Encoder der Grafikkarte mit einem Testbild (dauert wenige
Sekunden, im Hintergrund). Encoder, die auf diesem PC fehlerhafte Bilder liefern würden, werden übersprungen.
Ergebnis: **Einstellungen → Performance → Encoder testen**.

### An Freunde weitergeben

Am einfachsten den Link zur [neusten Version](https://github.com/Mogosrites/cliply/releases/latest) schicken – er
zeigt immer auf die aktuelle Version, und spätere Updates kommen über die App. Die Setup-Datei lässt sich natürlich
auch über OneDrive (Rechtsklick → **Teilen** → **Link kopieren**) oder einen USB-Stick weitergeben.

* **Jede Person hat ihre eigenen Clips**: Cliply hat kein Konto und keine Cloud. Clips, Einstellungen und Protokolle
  bleiben auf dem PC und beim Windows-Benutzer, bei dem aufgenommen wurde (`Videos\Cliply` des jeweiligen Benutzers).
  Es wird nichts an dich oder an andere übertragen; Internet braucht Cliply nur für die Update-Prüfung.
* Teilen sich mehrere Personen einen PC mit eigenen Windows-Konten, installiert jede Person Cliply in ihrem Konto
  und hat dort ihren eigenen Clip-Ordner.
* Wird der Windows-Ordner „Videos“ mit OneDrive gesichert, speichert Cliply die Clips stattdessen im lokalen
  `%USERPROFILE%\Videos\Cliply`, damit nicht jeder Clip hochgeladen wird. Wählt man selbst einen OneDrive-Ordner,
  zeigt Cliply in den Einstellungen einen Hinweis.
* Beim ersten Start erklärt ein Hinweis im Dashboard Hotkey, Sprachbefehl und Speicherort.
* Windows zeigt bei unsignierten Dateien einen SmartScreen-Hinweis: **Weitere Informationen → Trotzdem ausführen**.
  Manche Virenscanner prüfen neue, unsignierte Programme zusätzlich – das ist normal.
* **Smart App Control** (Windows 11, Windows-Sicherheit → App- & Browsersteuerung): Ist es eingeschaltet, lässt
  Windows unsignierte Programme nur durch, wenn Microsofts Cloud-Bewertung sie für sicher hält – das entscheidet
  sich für jede neue Datei neu und lässt sich nicht für einzelne Apps freischalten. Erlebt: Cliply 1.0–1.2 liefen,
  ein Zwischenstand von 1.3.0 wurde blockiert („Eine Anwendungssteuerungsrichtlinie hat diese Datei blockiert“), der
  nächste Build lief wieder. Blockiert Windows ein Update, holt Cliply automatisch die bisherige Version zurück.
  Abhilfe: Smart App Control ausschalten (lässt sich mit aktuellem Windows 11 später wieder einschalten) oder eine
  signierte Cliply-Version (Code-Signing-Zertifikat bzw. Microsoft Trusted Signing; auch dann kann eine neue App
  anfangs noch blockiert werden, bis sie genug Verbreitung hat).
* Lizenztexte aller enthaltenen Komponenten: **Einstellungen → Info & Diagnose → Lizenzen** (siehe [Lizenzen](#lizenzen)).

### Systemvoraussetzungen

* Windows 10 Version 2004 (Build 19041) oder neuer, Windows 11 empfohlen – 64-Bit
* Grafikkarte mit DirectX 11 (jede GPU der letzten ~10 Jahre)
* Für Hardware-Encoding: aktueller AMD-, NVIDIA- oder Intel-Grafiktreiber

### Deinstallation

Windows-Einstellungen → Apps → Installierte Apps → **Cliply** → Deinstallieren.
Deine Clips bleiben erhalten. Auf Wunsch werden auch Einstellungen und Protokolle entfernt.

---

## Bedienung

| Aktion | Standard-Hotkey |
|---|---|
| Clip speichern (letzte N Sekunden) | **Alt + F10** |
| Aufnahme pausieren / fortsetzen | Alt + F9 |
| Clip-Länge wechseln (5 → 10 → … → 120 s) | Alt + F8 |
| Aufnahme aktivieren / deaktivieren | – (frei belegbar) |
| Sprachbefehl ein / aus | – (frei belegbar) |

Alle Hotkeys sind unter **Einstellungen → Hotkeys** änderbar. Ist eine Kombination bereits von einem anderen
Programm belegt (z. B. NVIDIA-Overlay), zeigt Cliply das sofort an.

* **Dashboard**: Aufnahmezustand, Buffer-Füllstand, Clip-Länge, Auflösung/FPS, Encoder, Speicherplatz,
  CPU/RAM/GPU, Audiopegel, zuletzt gespeicherte Clips, Schnellzugriff (Clip-Länge, Qualität, Audio).
* **Bibliothek**: Clips abspielen, umbenennen, im Explorer zeigen, löschen; Suche, Spielfilter, Sortierung.
* **Tray-Symbol**: Rechtsklick für Speichern, Pause, Clip-Länge, Ordner, Beenden. Fenster schliessen
  → Cliply läuft im Hintergrund weiter (abschaltbar).
* **Dateinamen**: `Spiel_JJJJ-MM-TT_HH-MM-SS.mp4`, z. B. `Valorant_2026-11-30_19-45-23.mp4`.
  Das Spiel wird am Vordergrundfenster erkannt.
* **Pause** hält die Aufnahme an und leert den Puffer sofort: Nach dem Fortsetzen enthält ein Clip nur, was
  danach passiert ist.

### Starten: „Mit Windows starten“ und „Im Hintergrund starten“

| Einstellung | Bedeutung |
|---|---|
| **Mit Windows starten** | *Ob* Cliply nach dem Anmelden bei Windows von selbst startet. Aus: Cliply läuft nur, wenn du es öffnest. |
| **Im Hintergrund starten** | *Wie* Cliply dabei erscheint: an = nur als Symbol unten rechts im Infobereich (nimmt sofort auf, kein Fenster), aus = das Fenster öffnet sich. Gilt nur zusammen mit „Mit Windows starten“. |

Empfehlung: beides an – dann nimmt Cliply ab der Anmeldung unauffällig auf, und „Clip that“ oder Alt + F10
funktionieren sofort. Startest du Cliply selbst (Desktop-Symbol), öffnet sich immer das Fenster.

### Standardprofil

2560 × 1440 (bzw. das Seitenverhältnis deines Monitors), 60 FPS, H.264, Hardware-Encoder, Profil
„Balanced“ (≈ 40 Mbit/s bei 1440p60). Die Bildrate wird auf die Bildwiederholrate des Monitors begrenzt,
es wird nie hochskaliert.

---

## Sprachbefehl („Clip that“)

**Einstellungen → Auslöser → Sprachbefehl** einschalten (oder im Dashboard unter „Audio“). Danach genügt es,
einen deiner Befehle ins Mikrofon zu sagen – auch mitten im Satz („Oh mein Gott, clip that!“) –, und Cliply
speichert die letzten Sekunden wie mit dem Hotkey.

* **Im Spiel mit Headset** (z. B. Valorant): einfach „Clip that“ sagen. Cliply hört unabhängig von Push-to-Talk
  und Voice-Chat zu (dein Team hört den Befehl nur, wenn dein Mikrofon im Spiel offen ist). Der Clip wird etwa
  0,5 s nach dem Befehl gespeichert, auch wenn du direkt weiterredest. Ein Headset-Mikrofon ist ideal, weil es
  den Spielton nicht mitbekommt. Die Hardware-Stummschaltung am Headset schaltet auch den Sprachbefehl stumm.
  Wird das falsche Mikrofon verwendet: unter **Mikrofon für Sprachbefehle** das Headset auswählen.
* Klangähnliche Sätze wie „Click that“ oder „Clean that up“ lösen nicht aus.
* **Befehle** frei festlegen: Standard ist „Clip that“; eigene Wörter oder kurze Sätze auf Deutsch oder Englisch
  hinzufügen, z. B. „Fussball“ oder „Tor“. Cliply prüft beim Hinzufügen, ob die Spracherkennung jedes Wort kennt.
  Zwei Wörter lösen zuverlässiger aus als ein einzelnes kurzes Wort; Ein-Wort-Befehle brauchen deshalb etwas mehr
  Sicherheit, bevor sie auslösen.
* **Erkennung testen** (Einstellungen → Auslöser → Status): eine Minute lang deine Befehle sagen – Cliply zeigt zu
  jedem, ob er erkannt wurde und wie sicher („✓ „Clip that“ erkannt – Sicherheit 96 %“), speichert dabei aber
  keinen Clip. So prüfst du Mikrofon, Aussprache und Empfindlichkeit mit deiner eigenen Stimme.
* **Mikrofon** und **Empfindlichkeit** (Niedrig = weniger Fehlauslösungen, Hoch = reagiert auch auf undeutliche
  Aussprache) sind einstellbar, ebenso ein Hotkey zum Ein-/Ausschalten.
* **Datenschutz**: Die Erkennung läuft komplett offline auf dem PC (Vosk-Sprachmodelle, Deutsch und Englisch).
  Der Ton wird nur im Arbeitsspeicher ausgewertet; es wird weder Ton noch Text gespeichert, protokolliert oder
  angezeigt – nur welcher Befehl erkannt wurde. Windows zeigt während des Zuhörens das Mikrofon-Symbol in der Taskleiste.
* Ressourcen: je benötigter Sprache ca. 120–160 MB Arbeitsspeicher, kaum CPU-Last. Ist der Sprachbefehl aus,
  werden die Modelle wieder freigegeben. Standardmässig ist der Sprachbefehl ausgeschaltet.
* Voraussetzung: Unter Windows-Einstellungen → Datenschutz → Mikrofon muss „Desktop-Apps Zugriff erlauben“ aktiv sein.

---

## Elgato Stream Deck

### Plugin (empfohlen)

**Einstellungen → Auslöser → Stream Deck → Plugin installieren** (die Stream-Deck-App muss installiert sein).
Alternativ `Cliply.streamDeckPlugin` doppelklicken (im Programmordner unter `StreamDeck\` bzw. im Ordner `artifacts`).
Danach gibt es im Stream Deck die Kategorie **Cliply** mit diesen Aktionen:

| Aktion | Taste zeigt |
|---|---|
| Clip speichern | farbig, wenn der Replay-Buffer läuft; ✓ nach dem Speichern |
| Pause / Fortsetzen | Pause- bzw. Play-Symbol je nach Zustand |
| Clip-Länge wechseln | aktuelle Länge, z. B. „30 s“ |
| Sprachbefehl an / aus | Mikrofon farbig bzw. durchgestrichen |
| Aufnahme an / aus | Zustand des Replay-Buffers |

Läuft Cliply nicht, zeigen die Tasten „Cliply aus“. Das Plugin spricht lokal über eine Named Pipe mit Cliply.

### Ohne Plugin

1. **Aktion „Hotkey“** (System) mit deinem Speichern-Hotkey, z. B. Alt + F10.
2. **Aktion „Öffnen“** mit einem Befehl (wird an das laufende Cliply weitergereicht):

```
"%LOCALAPPDATA%\Programs\Cliply\Cliply.exe" --save-clip
```

Weitere Befehle: `--save-clip [Sekunden]`, `--toggle-pause`, `--pause`, `--resume`, `--start`, `--stop`,
`--toggle-recording`, `--clip-length 30`, `--cycle-length`, `--toggle-voice`, `--voice-on`, `--voice-off`,
`--status` (JSON), `--show`, `--quit`.

Steuer-Pipe für eigene Integrationen: `\\.\pipe\Cliply.Control.<Benutzername>`, eine Zeile Befehl → eine Zeile
Antwort (z. B. `status` → JSON mit Zustand, Buffer, Auflösung, Encoder, Sprachbefehl).

---

## Updates

Cliply sucht höchstens einmal pro Tag nach einer neuen Version (abschaltbar unter **Einstellungen → Info & Diagnose**)
und meldet sie im Infobereich. Installiert wird über **Jetzt aktualisieren** bzw. das Tray-Menü:

1. Cliply lädt das neue Setup von dieser GitHub-Seite herunter.
2. Es installiert nur, wenn die Update-Information mit dem Cliply-Schlüssel **signiert** ist und die Datei genau zur
   signierten Prüfsumme passt – ein manipuliertes oder fremdes Update wird abgelehnt.
3. Das Setup legt die bisherige Version zur Seite, installiert die neue und startet sie. Lässt Windows die neue
   Version nicht laufen (z. B. Smart App Control) oder beendet sie sich sofort, kommt **automatisch die bisherige
   Version zurück**. Protokoll: `%LOCALAPPDATA%\Cliply\logs\update.log`.

Bei der Prüfung wird nur die Datei `latest.json` abgefragt – keine Kennung, keine Einstellungen, nichts über dich
oder deine Aufnahmen.

---

## Datenschutz

* **Keine Verbindung nach aussen** ausser der Update-Prüfung (höchstens täglich, abschaltbar): kein Konto, keine
  Telemetrie. Gemessen: Während Aufnahme und Sprachbefehl hatte Cliply keine einzige Netzwerkverbindung. Sonst gibt es
  nur die lokale Verbindung des Stream-Deck-Plugins zur Stream-Deck-App (127.0.0.1) – Tastendrücke und Statusanzeigen.
* **Laufende Aufnahme nur im Arbeitsspeicher**: Sie umfasst nur die eingestellte Clip-Länge (plus höchstens 1 Sekunde
  bis zum nächsten Schlüsselbild, an dem ein Video beginnen muss). Älteres wird laufend gelöscht und der Speicher
  mit Nullen überschrieben. Gemessen: 30 s Aufnahme → 0,3 KB auf die Festplatte (nur Protokollzeilen).
  Pausieren oder Stoppen leert den Puffer sofort.
* **Clips** entstehen nur, wenn du sie auslöst (Hotkey, „Clip that“, Stream Deck, Tray), und bleiben auf diesem PC.
* **Sprachbefehl**: Ton nur im Arbeitsspeicher, kein Speichern, kein Protokoll von Gesprochenem.
* **„Diagnose kopieren“** ersetzt deinen Windows-Benutzernamen (auch in Pfaden) durch Platzhalter.
* **Absturzberichte**: Sollte Cliply abstürzen, enthält ein Windows-Fehlerbericht keinen Speicherinhalt (also keine
  Bild- oder Tondaten).
* Was Windows selbst an allgemeinen Diagnosedaten sammelt, legst du unter Windows-Einstellungen → Datenschutz und
  Sicherheit → Diagnose und Feedback fest; Aufnahmen gehören nicht dazu.

---

## Speicherorte

| Was | Wo |
|---|---|
| Clips | `Videos\Cliply` des Windows-Benutzers (änderbar; wird „Videos“ mit OneDrive gesichert: `%USERPROFILE%\Videos\Cliply`) |
| Einstellungen | `%APPDATA%\Cliply\settings.json` |
| Protokolle, Vorschaubilder, Encoder-Test | `%LOCALAPPDATA%\Cliply` |
| Programm | `%LOCALAPPDATA%\Programs\Cliply` |

---

## Fehlerbehebung

| Problem | Lösung |
|---|---|
| Hotkey reagiert nicht | Einstellungen → Hotkeys: andere Kombination wählen (Hinweis „bereits belegt“). |
| Kein Hardware-Encoder | Grafiktreiber aktualisieren, dann Einstellungen → Performance → **Encoder testen**. |
| H.265-Clip spielt in Cliply nicht ab | „HEVC-Videoerweiterungen“ aus dem Microsoft Store installieren oder „Im Standard-Player öffnen“. |
| Gelber Rahmen um den Bildschirm | Tritt nur bei „Windows Graphics Capture“ auf → Aufnahmemethode „Automatisch“ verwenden. |
| Schwarzes Bild bei Netflix & Co. | Kopiergeschützte Inhalte werden von Windows bewusst ausgeblendet. |
| HDR-Monitor: Farben blass | Aufnahme erfolgt in SDR; HDR-Aufnahme ist noch nicht unterstützt. |
| Sonstiges | Einstellungen → Info & Diagnose → **Diagnose kopieren** (enthält Logs, Hardware, Encoder-Test). |

---

## Testumfang dieser Version

Getestet auf Surface Pro (Intel Core Ultra 5 236V, Intel Arc 130V, 2880 × 1920 @ 60 Hz, Windows 11 25H2):

* Desktop Duplication und Windows Graphics Capture, inkl. Mauszeiger; Sperrbildschirm/UAC → automatische Wiederaufnahme
* Encoder mit Dekodier- und Farbprüfung: Quick Sync H.264/H.265, Media Foundation (Zero-Copy + RAM), x264, x265
* 2160 × 1440 @ 60 FPS: ~3–5 ms pro Frame, 0–1 ausgelassene Frames, ~4 % CPU
* Ringbuffer: konstanter Speicher, mehrere Clips hintereinander ohne Unterbrechung, Clip-Längenwechsel live
* A/V-Synchronität: Abweichung ≈ 11 ms (unter einem Frame)
* Globale Hotkeys (simulierte Tastendrücke), Kommandozeile/Named Pipe, Installation und Deinstallation
* Sprachbefehl mit synthetischer Sprache (Windows-Stimmen), 13 Aufnahmen je sauber und mit Headset-typischem
  Tastaturgeräusch: „Clip that“ und „Fussball“ allein, im Satz und mitten im Dauerreden erkannt (im Schnitt 0,5 s
  nach dem Befehl statt bis zu 9 s); normale Sätze, Gaming-Callouts und Klangähnliches („Click that“, „Clean that up“,
  „der Ball ist weg“) lösten nicht aus – 26 von 26 bei mittlerer Empfindlichkeit (Standard); bei „Niedrig“ bzw.
  „Hoch“ je 25 von 26 (wie erwartet: ein undeutliches „Fussball“ wird verworfen bzw. „der Ball“ löst aus);
  Mikrofon-Abgriff in der App geprüft. Eine echte menschliche Stimme wurde nicht getestet – dafür gibt es
  „Erkennung testen“.
* Datenschutz gemessen: 0 Netzwerkverbindungen während Aufnahme und Sprachbefehl, 0,3 KB Festplattenzugriff in 30 s
  Aufnahme; Puffer beim Pausieren leer (0,0 s), Clip nach dem Fortsetzen enthält nur die Zeit danach
* Updates: echtes Update 1.3.0 → 1.3.1 aus der App (Signatur geprüft, Download, Setup, neue Version lief nach 8 s,
  alte danach gelöscht, Autostart/Verknüpfung unverändert); Rückfall bei simuliert blockiertem Start (bisherige
  Version zurück und gestartet, Hinweis in der App); mit eingeschaltetem Smart App Control lief das Update
  1.2.0 → 1.3.0 durch; 9 von 9 Sicherheitstests (manipuliertes Manifest, fremder Schlüssel, veränderte Datei,
  ältere Version, fehlende Version) bestanden
* Fremde PCs: Clip-Ordner und Sprachmodell in Pfaden mit Umlauten und Sonderzeichen (z. B. Benutzername „Jürg ł“),
  keine Abhängigkeit von nachzuinstallierenden Laufzeiten (Visual C++ usw.), keine persönlichen Daten im Paket
* Stream-Deck-Plugin gegen einen Stream-Deck-Simulator: Registrierung, Statusanzeige, Clip speichern, Pause,
  Clip-Länge, Sprachbefehl – eine echte Stream-Deck-Hardware/-App stand nicht zur Verfügung

**Nicht physisch getestet** (keine entsprechende Grafikkarte im Testgerät): AMD AMF und NVIDIA NVENC.
Beide nutzen dieselben, hier getesteten Codepfade (Zero-Copy über D3D11 bzw. Systemspeicher). Der automatische
Encoder-Test beim ersten Start prüft sie auf dem Haupt-PC; schlägt einer fehl, wechselt Cliply automatisch zum
nächsten funktionierenden Encoder. Bei Problemen hilft „Diagnose kopieren“.

---

## Entwicklung

Voraussetzung: .NET 10 SDK (kein Visual Studio nötig). FFmpeg und die Sprachmodelle sind zu gross für git und
werden einmal nachgeladen:

```
powershell -ExecutionPolicy Bypass -File tools\fetch-third-party.ps1
powershell -ExecutionPolicy Bypass -File tools\build.ps1
```

erzeugt `artifacts\Cliply-Setup-<Version>.exe`, `artifacts\Cliply-<Version>-portable.zip`, `artifacts\publish\Cliply`
und `artifacts\release` (die Dateien einer GitHub-Version inkl. signierter `latest.json`).

**Veröffentlichen:** Die Update-Information wird mit einem privaten Schlüssel signiert, der nur auf dem Release-PC liegt
(`%APPDATA%\Cliply-Release\update-signing-key.pem`, nie veröffentlichen, sicher aufbewahren – ohne ihn können
installierte Versionen keine Updates mehr annehmen). Der öffentliche Teil steht in
`src/Cliply.Core/Updates/UpdateKey.cs`. Neue Version: `Version` in `Directory.Build.props` und im Stream-Deck-Manifest
erhöhen, `docs/release-notes/<Version>.txt` schreiben, bauen, dann
`gh release create v<Version> artifacts\release\* --notes-file docs\release-notes\<Version>.txt`.
Vor dem Veröffentlichen lässt sich ein Update lokal testen: Cliply mit der Umgebungsvariable
`CLIPLY_UPDATE_MANIFEST=http://127.0.0.1:<Port>/latest.json` starten (die Signatur wird trotzdem geprüft).

| Projekt | Inhalt |
|---|---|
| `src/Cliply.Core` | Engine ohne UI: Capture, Encoder, Ringbuffer, Audio, Muxer, Bibliothek, Hotkeys, Einstellungen |
| `src/Cliply.App` | WinUI-3-Oberfläche, Tray, Single-Instance, Steuer-Pipe |
| `src/Cliply.Setup` | Installer (WinForms, eine Datei, ohne Fremd-Tools) |
| `src/Cliply.StreamDeck` | Stream-Deck-Plugin (Backend-EXE, Manifest, Tastenbilder) |
| `tests/Cliply.SelfTest` | Automatisierte Tests: `probe`, `pattern`, `live`, `engine`, `verify`, `voice`, `voicepath`, `anonymize`, `folders`, `update`, `streamdeck` |
| `tools/` | Build-Skript, Fremddateien laden, Icon- und Stream-Deck-Grafik-Generator, `Cliply.ReleaseTool` (Schlüssel, signiertes Update-Manifest) |

Architektur und Entscheidungen: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Lizenzen

**Cliply** steht unter der **GNU General Public License v3** ([LICENSE](LICENSE)) – nötig, weil es FFmpeg
(BtbN-Build „gpl-shared“, inkl. x264/x265, ebenfalls GPL v3) verwendet. Der Quellcode ist dieses Repository.

Alle Lizenztexte der enthaltenen Komponenten liegen im Programmordner unter `licenses\` (Übersicht:
`THIRD-PARTY-NOTICES.txt` mit den Links zum FFmpeg-Quellcode; in der App unter
**Einstellungen → Info & Diagnose → Lizenzen**).
Weitere Komponenten: FFmpeg.AutoGen (MIT), Vortice.Windows und SharpGen.Runtime (MIT), .NET (MIT),
Windows App SDK (Microsoft Software License Terms), Vosk-Spracherkennung und Sprachmodelle
„vosk-model-small-de/en-us“ (Apache 2.0).
