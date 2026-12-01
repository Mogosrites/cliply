# Cliply – Technische Architektur

Stand: Phase 1 (Planung). Dieses Dokument beschreibt die Architektur, die Entscheidungen
dahinter, die technischen Risiken und den Entwicklungsplan.

---

## 1. Ziele und Rahmenbedingungen

| Ziel | Konsequenz für die Architektur |
|---|---|
| Rückwirkendes Speichern („Instant Replay“) ohne vorherige manuelle Aufnahme | Permanente Aufnahme in einen **Ringbuffer aus bereits kodierten Paketen** |
| Speichern ohne Unterbrechung der Aufnahme | Speichern = Snapshot + Muxing in separatem Thread, **kein Neustart von Capture/Encoder** |
| Niedrige Last beim Gaming (1440p60) | Capture & Farbkonvertierung auf der GPU, **Hardware-Encoder**, kein Rohvideo im RAM |
| Begrenzter RAM-Verbrauch | Buffer hält nur „Clip-Länge + 1 GOP“, zusätzlich harte Byte-Obergrenze |
| Läuft auf diesem PC **und** auf dem Haupt-PC | Self-contained Build, FFmpeg mitgeliefert, **Hardware wird zur Laufzeit erkannt**, Fallback-Kette |
| Windows 10 + 11 | Mindestversion Windows 10 2004 (19041); neuere APIs nur nach Laufzeitprüfung |

## 2. Technologie-Entscheidungen

| Bereich | Entscheidung | Begründung |
|---|---|---|
| Sprache/Runtime | **C# / .NET 10 (LTS)** | Aktuelle Langzeit-Support-Version (bis Nov. 2028). .NET 11 ist nur STS. |
| UI | **WinUI 3 (Windows App SDK 2.x)**, unpackaged, self-contained | Native Windows-11-Optik (Mica, Fluent), keine Installation von Runtimes nötig |
| Bildschirmaufnahme | **DXGI Desktop Duplication** für Monitore (Standard), **Windows Graphics Capture (WGC)** für Fenster und als Fallback; Direct3D 11 via *Vortice* | Beide offizielle APIs ohne Injizieren in Spiele (Anti-Cheat-sicher, z. B. Vanguard). Desktop Duplication zeigt nie einen gelben Aufnahmerahmen und läuft gleich auf Windows 10 und 11 |
| Skalierung/Farbraum | **D3D11 Video Processor** (BGRA → NV12, BT.709, Skalierung) | Läuft auf der Video-Hardware der GPU, praktisch keine CPU-Last |
| Encoding/Muxing | **FFmpeg 9.1 als Bibliothek** (libavcodec/libavformat via *FFmpeg.AutoGen*) | Kein ffmpeg.exe-Prozess mit Rohvideo-Pipe (bei 1440p60 wären das ~880 MB/s). Pakete landen direkt im Ringbuffer. |
| Hardware-Encoder | AMD **AMF**, NVIDIA **NVENC**, Intel **Quick Sync**, **Media Foundation** (Hardware), Fallback **x264/x265** | Automatische Auswahl nach GPU-Hersteller, Selbsttest, Fallback-Kette |
| Audio | **WASAPI** (Loopback für Systemaudio, Capture für Mikrofon), AAC via FFmpeg | Native Windows-Audio-API, Zeitstempel über QueryPerformanceCounter → saubere A/V-Synchronisation |
| Installer | **Inno Setup**, Installation pro Benutzer (keine Admin-Rechte) + portable ZIP | Einfache Übertragung auf den Haupt-PC |

Bewusst **nicht** verwendet: MSIX (Zertifikat nötig, umständlich auf zweitem PC), Hooking/Injection in Spiele
(Anti-Cheat-Risiko), MVVM-/DI-Frameworks (unnötige Abhängigkeiten).

## 3. Komponenten

```
┌──────────────────────────── Cliply.App (WinUI 3) ────────────────────────────┐
│  MainWindow ─ Dashboard │ Bibliothek │ Player │ Einstellungen                 │
│  TrayIcon (Shell_NotifyIcon) · SingleInstance/CommandServer (Named Pipe)      │
└───────────────┬───────────────────────────────────────────────┬───────────────┘
                │ Befehle / Status (thread-sicher)               │
┌───────────────▼───────────────── Cliply.Core ──────────────────▼──────────────┐
│ Engine        RecordingEngine (Zustandsautomat, Watchdog, Neustart-Logik)     │
│ Capture       D3DDevice · MonitorEnumerator · WgcCaptureSource · FrameConverter │
│ Encoding      FFmpegRuntime · EncoderCatalog/Probe · VideoEncoder · AudioEncoder│
│ Audio         WasapiDevices · WasapiSource · AudioMixer                         │
│ Replay        ReplayBuffer (Ringbuffer kodierter Pakete, Chunk-Speicher)        │
│ Clips         ClipSaver (Muxer) · ClipLibrary · Thumbnails · StorageManager     │
│               GameDetector                                                      │
│ Hotkeys       HotkeyManager (RegisterHotKey, eigener Message-Thread)            │
│ Settings      SettingsStore (JSON, atomares Schreiben, Validierung)             │
│ Diagnostics   Log (Datei + Speicher) · PerfMonitor (CPU/RAM/GPU via PDH)        │
└───────────────────────────────────────────────────────────────────────────────┘
```

Die Engine hat **keine UI-Abhängigkeit**. Dadurch läuft die Aufnahme unabhängig davon,
ob ein Fenster offen ist, und die Engine ist mit einem Konsolen-Testprogramm automatisiert testbar.

## 4. Video-Datenfluss

```
 Desktop Duplication: AcquireNextFrame(Timeout 0) direkt im Pacer-Takt (blockierendes Warten
 würde die D3D-Gerätesperre halten) – bzw. WGC FrameArrived bei Fensteraufnahme
 (GPU-Textur BGRA, nur bei Bildänderung; Mauszeiger per Shader, nur sein Bereich wird gesichert)
        │  CopyResource (GPU)
        ▼
 „Latest Frame“-Textur ──────────────┐
                                      │  Pacer-Thread (feste FPS, High-Res-Timer)
                                      ▼
                     D3D11 Video Processor: Skalieren + BGRA→NV12 (BT.709)
                                      │
          ┌───────────────────────────┴────────────────────────────┐
          ▼ Zero-Copy (AMF, NVENC, Media Foundation)                ▼ System-RAM-Pfad (QSV, x264, Fallback)
   NV12-Textur aus FFmpeg-HW-Frame-Pool                      Staging-Textur-Ring → AVFrame (NV12)
          └───────────────────────────┬────────────────────────────┘
                                      ▼
                        Encoder (H.264/H.265, GOP = 1 s, keine B-Frames)
                                      ▼
                    ReplayBuffer (kodierte Pakete, Zeitstempel in µs)
```

* **Konstante Framerate:** WGC liefert nur bei Bildänderungen. Der Pacer-Thread kodiert in festem Takt
  das jeweils neueste Bild (Duplikat, wenn sich nichts geändert hat). Bei Überlast werden Takte
  übersprungen, die Zeitstempel bleiben korrekt (keine A/V-Drift).
* **Feste Ausgabegrösse:** Auflösungswechsel (Spiel wechselt Modus, Fenster wird vergrössert) werden mit
  korrektem Seitenverhältnis in die feste Ausgabegrösse skaliert – **ohne** Neustart und ohne Buffer-Verlust.
* **Auflösungs-Presets** behalten das Seitenverhältnis: „1440p“ auf einem 16:9-Monitor = 2560×1440,
  auf einem 3:2-Display = 2160×1440, auf 21:9 = 3440×1440. Es wird nie hochskaliert.
* **FPS** werden auf die Bildwiederholrate des Monitors begrenzt (144 FPS auf 60-Hz-Monitor ergäbe nur Duplikate).

## 5. Replay Buffer (echter Ringbuffer)

* Gespeichert werden **kodierte** Pakete (bei 1440p60 / 40 Mbit/s ≈ 5 MB pro Sekunde), nicht Rohbilder
  (wären ≈ 330 MB pro Sekunde).
* Speicher: grosse, wiederverwendete **Chunks** (4 MB, im Pinned Object Heap) statt Einzelallokationen →
  keine GC-Spitzen, kein Fragmentieren.
* **Eviction:** Es bleibt immer genau der neueste Keyframe ≤ (jetzt − Clip-Länge) erhalten, alles davor wird
  verworfen (GOP-weise). Zusätzlich harte Obergrenze in MB (Standard 2 GB).
* **Speichern ohne Kopieren und ohne Blockieren:** Ein Snapshot erhöht Referenzzähler der betroffenen Chunks.
  Der Encoder schreibt ungestört weiter; Chunks werden erst freigegeben, wenn Buffer **und** Speichervorgang
  sie nicht mehr brauchen.
* Clip-Länge ändern wirkt sofort, ohne Neustart (der Buffer wächst bzw. schrumpft).

## 6. Audio-Pipeline und Synchronisation

* Je Quelle (Systemaudio = WASAPI-Loopback, Mikrofon = WASAPI-Capture) ein Thread; jedes Paket trägt den
  QPC-Zeitstempel des Geräts. Umwandlung auf 48 kHz Stereo Float mit libswresample.
* Ein **Mixer** erzeugt auf der gemeinsamen Zeitachse (dieselbe wie Video) Blöcke à 1024 Samples.
  Lücken (z. B. Loopback liefert bei Stille nichts) werden mit Stille gefüllt; Uhrdrift > 30 ms wird resynchronisiert.
* Spuren: Spur 1 = Mix (spielt in jedem Player); optional Spur 2 = System, Spur 3 = Mikrofon.
* Geräte-Wechsel (Headset ein-/ausgesteckt, Standardgerät geändert) → Quelle startet automatisch neu.

## 7. Clip-Speicherung

1. Hotkey/Button/Tray/Named-Pipe → `SaveClip()`; Zeitpunkt T wird sofort festgehalten.
2. Nach ~250 ms (Encoder- und Audio-Latenz) Snapshot: neuester Keyframe ≤ T − Länge bis T.
3. Muxing per libavformat in `Name.mp4.part`, danach atomares Umbenennen → nie halbfertige Dateien.
4. Dateiname `Spiel_JJJJ-MM-TT_HH-MM-SS.mp4` (Spiel = Prozess des Vordergrundfensters, bekannte Spiele
   werden schön benannt, z. B. `VALORANT-Win64-Shipping.exe` → `Valorant`). Metadaten im MP4.
5. Thumbnail (erstes Bild, FFmpeg-Decoder), Bibliothek aktualisieren, Speicherlimit prüfen, kurzer Bestätigungston.

## 8. Threading

| Thread | Aufgabe |
|---|---|
| WGC-Worker (System) | Frame kopieren in „Latest“-Textur |
| Pacer (MMCSS „Capture“, hohe Priorität) | Konvertieren + Kodieren im festen Takt |
| Audio je Quelle (MMCSS „Audio“) | WASAPI lesen, resamplen |
| Audio-Mixer | Mischen, AAC kodieren |
| Speichern (Task, seriell) | Snapshot muxen, Thumbnail |
| Message-Thread (verstecktes Fenster) | Hotkeys, Tray, Display-Änderungen, Explorer-Neustart |
| UI-Thread | WinUI, liest Status alle 500 ms (nur wenn Fenster sichtbar) |

D3D11: Gerät mit `SetMultithreadProtected(TRUE)`; Sequenzen über einen gemeinsamen Lock.

## 9. Fehlerbehandlung und Robustheit

* **Encoder-Fallback-Kette:** gewählter Encoder → anderer Eingabepfad (Zero-Copy → System-RAM) →
  nächster Hardware-Encoder → Software (x264). Jeder Schritt wird geloggt und im Dashboard angezeigt.
* **Encoder-Selbsttest:** Testbild (Farbfelder) durch die echte Pipeline kodieren, wieder dekodieren und
  Farben prüfen. Erkennt auch „Encoder öffnet, liefert aber Müll“ – wichtig für ungetestete GPUs.
* **Watchdog:** Monitor getrennt, Gerät verloren (Treiber-Update/TDR), Sperrbildschirm → automatischer
  Neustart mit Backoff (1 s, 2 s, 5 s, 10 s …).
* Speichern läuft in try/catch, Fehler beenden nie die Aufnahme. Unvollständige `.part`-Dateien werden aufgeräumt.
* Logs: `%LOCALAPPDATA%\Cliply\logs` (7 Tage), FFmpeg-Meldungen inklusive; „Diagnose kopieren“ in den Einstellungen.

## 10. Lauffähigkeit auf mehreren PCs (dieses Gerät + Haupt-PC)

* **Self-contained**: .NET-Runtime und Windows App SDK sind im Programmordner – auf dem Haupt-PC muss nichts
  vorinstalliert werden. FFmpeg-DLLs werden mitgeliefert.
* **Nichts ist auf dieses Gerät zugeschnitten**: Monitore, Bildwiederholraten, GPU-Hersteller, verfügbare
  Encoder und Audiogeräte werden beim Start erkannt. Einstellungen verweisen auf „Hauptmonitor“ /
  „Standardgerät“, solange nichts Spezifisches gewählt ist.
* Dieses Gerät (Intel Arc, Quick Sync) testet den Zero-Copy-Pfad über Media Foundation und den
  System-RAM-Pfad über Quick Sync. AMD-AMF und NVENC nutzen dieselben Pfade, sind hier aber **nicht
  physisch testbar** → Selbsttest + Fallback + Logs auf dem Haupt-PC.
* Installer pro Benutzer (ohne Admin) nach `%LOCALAPPDATA%\Programs\Cliply`, alternativ portable ZIP.

## 11. Stream-Deck-Vorbereitung

* Globale Hotkeys (RegisterHotKey) – funktionieren mit der Stream-Deck-Aktion „Hotkey“.
* Kommandozeile: `Cliply.exe --save-clip | --toggle-pause | --start | --stop | --clip-length 30`
  → leitet an die laufende Instanz weiter (Stream-Deck-Aktion „Öffnen“).
* Named Pipe `\\.\pipe\Cliply.Control` mit JSON-Befehlen inkl. `status` → Grundlage für ein späteres
  Plugin, das den Aufnahmezustand auf der Taste anzeigt.

## 12. Technische Risiken und Gegenmassnahmen

| Risiko | Gegenmassnahme |
|---|---|
| AMF/NVENC hier nicht testbar (Intel-GPU) | Gleiche Codepfade mit Media Foundation/QSV getestet, Selbsttest mit Dekodier-Prüfung, Fallback-Kette, ausführliche Logs |
| WinUI 3 ohne Visual Studio bauen | Früh testen; Plan B: WPF mit Fluent-Theme (Engine bleibt unverändert) |
| Gelber WGC-Aufnahmerahmen (Windows 10; unpaketierte Prozesse) | **Gelöst:** Monitoraufnahme über Desktop Duplication (nie ein Rahmen); WGC nur für Fenster |
| Desktop Duplication bei Sperrbildschirm/UAC nicht verfügbar | Automatische Wiederaufnahme mit Back-off, Aufnahme läuft weiter |
| dotnet publish lässt XAML-Ressourcen (*.xbf, .pri) weg | Eigenes MSBuild-Target kopiert sie; Build-Skript prüft ihr Vorhandensein |
| HDR-Monitore: SDR-Aufnahme kann blass wirken | Dokumentiert (HDR-Capture ist spätere Ausbaustufe) |
| Software-Encoding 1440p60 sehr CPU-lastig | Nur als Fallback, Warnung im Dashboard bei Frame-Drops |
| H.264 über 4096 px Breite (Super-Ultrawide) | Automatische Begrenzung bzw. Hinweis auf H.265 |
| H.265-Wiedergabe in der App braucht „HEVC-Videoerweiterungen“ | Fallback „Im Standard-Player öffnen“ |
| Hotkey bereits von anderer App belegt | Erkennung bei Registrierung, Hinweis in der UI |
| Geschützte Inhalte (DRM) erscheinen schwarz | Systembedingt, dokumentiert |
| Unsigniertes Setup → SmartScreen-Hinweis | Dokumentiert („Weitere Informationen → Trotzdem ausführen“) |

## 13. Entwicklungsplan und Tests

| Phase | Inhalt | Test |
|---|---|---|
| 2 – MVP | FFmpeg-Anbindung, D3D11/WGC-Capture, Konverter, Encoder, Ringbuffer, Muxer, Hotkey | Konsolen-Selbsttest: Live-Aufnahme, 2 Clips ohne Neustart, Dauer/FPS/Auflösung/Keyframes per ffprobe, Einzelbilder visuell prüfen, RAM-Grenze |
| 3 – UI | Dashboard, Bibliothek, Player, Einstellungen, Tray, Hintergrundbetrieb | App starten, Screenshots, Bedienung aller Funktionen |
| 4 – Optimierung | Audio (System/Mikrofon, separate Spuren), Encoder-Selbsttest, Watchdog, PerfMonitor | A/V-Sync-Test mit Testton, Monitor-/Auflösungswechsel, CPU/GPU-Last messen |
| 5 – Fertigstellung | Self-contained Publish, Inno-Setup-Installer, portable ZIP, Doku | Installation/Deinstallation testen |

## 14. Stand nach der Umsetzung (Messwerte)

Testgerät: Surface Pro, Intel Core Ultra 5 236V, Intel Arc 130V, 2880 × 1920 @ 60 Hz, Windows 11 25H2.

| Messung | Ergebnis |
|---|---|
| Kodierung 2160 × 1440 @ 60 FPS (Quick Sync, Desktop Duplication) | 3–5 ms/Frame, 0–1 ausgelassene Frames |
| CPU / RAM (inkl. 15-s-Buffer) | ≈ 4 % / ≈ 310 MB |
| GPU-Einheiten (iGPU) | Videoprozessor 36 %, Encoder 34 %, 3D 20 %, Kopie 9 % (getrennte Einheiten) |
| Speichern eines 10-s-Clips | ≈ 0,3–0,4 s, Aufnahme läuft weiter |
| A/V-Versatz | ≈ 11 ms |
| Encoder-Selbsttest (Kodieren → Dekodieren → Farbvergleich) | QSV, Media Foundation (Zero-Copy/RAM), x264, x265: bestanden |

Offene Ausbaustufen: HDR-Aufnahme, eigenes Stream-Deck-Plugin (Pipe-Protokoll existiert), Direktkonvertierung
aus der Desktop-Duplication-Textur ohne Zwischenkopie (spart weitere GPU-Last auf iGPUs), Prozess-Loopback
(Cliply-eigene Töne aus dem Systemaudio ausschliessen).

## 15. Version 1.1: Sprachbefehl und Stream Deck

### Sprachbefehl
| Entscheidung | Begründung |
|---|---|
| **Vosk** (Kaldi, offline) mit kleinen Modellen für Deutsch und Englisch, im Paket enthalten | Windows' eigene Spracherkennung ist je nach installierten Sprachpaketen vorhanden oder nicht (hier nur Deutsch) – Vosk verhält sich auf jedem PC gleich und braucht kein Internet |
| Eigener WASAPI-Abgriff (16 kHz mono), unabhängig von der Mikrofonaufnahme im Clip | Sprachbefehl funktioniert auch, wenn das Mikrofon nicht mit aufgenommen wird |
| Grammatik = Befehle **+ ~250 häufige Alltags-/Gaming-Wörter als „Konkurrenz“** + [unk] | Gemessen: reine Befehls-Grammatik → Einzelwörter wie „Fussball“ lösen bei beliebiger Sprache aus (4/4 Fehlauslösungen). Freie Erkennung → keine Fehlauslösungen, aber 10× CPU und schwache Einzelwort-Erkennung. Mit Füllwörtern: 8/8 Tests richtig bei 0,07× Echtzeit |
| Wortschatz-Prüfung beim Hinzufügen (Model.FindWord), Schreibvarianten ss/ß, ae/ä … | Unbekannte Wörter werden sofort gemeldet statt still ignoriert |
| Modelle nur laden, wenn Sprachbefehl aktiv und Aufnahme läuft; danach freigeben | ~120–160 MB RAM je Sprache nur bei Bedarf (OpenBLAS auf 1 Thread begrenzt) |
| Abklingzeit 3 s, Konfidenzschwelle je nach Empfindlichkeit | Keine Mehrfach-Clips durch einen Befehl |

### Stream Deck
| Entscheidung | Begründung |
|---|---|
| Natives Plugin (C#-EXE, eigenständig, getrimmt, 11 MB) statt Node.js | Keine Abhängigkeit von der Node-Version der Stream-Deck-App, vollständig mit eigenem Simulator testbar |
| Kommunikation über die vorhandene Named Pipe | Kein offener Netzwerk-Port in Cliply; nur der eigene Benutzer hat Zugriff |
| Statusabfrage alle 1,5 s, Tasten nur bei Änderung aktualisiert | Aktuelle Anzeige ohne unnötige Last |
| Paket `.streamDeckPlugin` liegt im Programmordner; Installation per Knopf in den Einstellungen | Ein Klick, auch auf dem Haupt-PC |

Getestet: Sprachbefehl mit synthetischer Sprache (Windows-Stimmen Zira/Hedda) inkl. Negativsätzen; Plugin gegen einen
selbst gebauten Stream-Deck-WebSocket-Simulator (Registrierung, willAppear, keyDown → setState/setTitle/showOk).
Nicht getestet: echte Stream-Deck-Hardware/-App, echte Stimme unter Spielgeräuschen.

## 16. Version 1.2: Sprachbefehl im Spiel, Weitergabe an andere PCs

### Sprachbefehl beim Dauerreden
| Entscheidung | Begründung |
|---|---|
| **Früherkennung**: alle 200 ms die laufende Hypothese (PartialResult) prüfen; enthält sie einen vollständigen Befehl (weiteres Wort danach oder 300 ms unverändert), wird die Äusserung sofort abgeschlossen (FinalResult) und wie bisher mit Konfidenz bewertet | Vosk schliesst eine Äusserung erst nach einer Pause ab. Gemessen ohne Früherkennung: 1,3–9,3 s Verzögerung, wenn man nach „Clip that“ weiterredet; mit: Ø 0,5 s, max. 0,7 s. Konfidenzprüfung bleibt unverändert, also keine zusätzlichen Fehlauslösungen |
| Befehle bleiben **ein** Grammatik-Eintrag; zusätzlich **Köder-Einträge** mit klangähnlichem Wort („click that“, „flick that“ …) | Vosk gewichtet alle Einträge gleich: ein Zwei-Wort-Befehl ist „billiger“ als zwei Einzelwörter und schluckte „Click that“ (100 % Konfidenz). Getestet: Befehl in Einzelwörter zerlegen → „Clip that“ wurde oft als „clipped that“ verpasst (6 Fehler bei mittlerer Empfindlichkeit); Köder-Einträge → „Click that“ erkannt, „Clip that“ weiterhin 100 % |
| Füllwörter dürfen weder eine andere Schreibweise („groß“/„gross“) noch ein Teil eines Befehlsworts sein („ball“ in „fussball“) | Gemessen: „ball“ als Füllwort spaltete „Fussball“ in „fussball ball“ (54 %), „volleyball“ stahl „Fussball“ ganz |
| Mehr Gaming-Füllwörter (click, clean, flick, clutch, headshot …) | „Clean that up“ löste vorher als „Clip that“ aus |
| Testsatz: 13 Aufnahmen (Windows-Stimmen) × sauber / Headset mit Tastatur / Laptop-Mikrofon mit lauter Tastatur | Mittlere Empfindlichkeit: 25/26 (sauber + Headset); einziger Fehler „der Ball ist weg“ mit Tastaturgeräusch genau an der Schwelle (75 %). Laptop-Mikrofon mit lauter Tastatur ist deutlich schwieriger (10/13) |

### Weitergabe an andere PCs
| Entscheidung | Begründung |
|---|---|
| Sprachmodell-Pfad bei Nicht-ASCII-Zeichen als 8.3-Kurzpfad an libvosk übergeben, leeres Modell als Fehler melden | libvosk bekommt den Pfad als ANSI-String. Getestet: Ordner „Jürg ł“ → Modell lädt nicht (leerer Handle, die App wäre beim Erkennen abgestürzt); mit Kurzpfad lädt es |
| Clip-Pfade: FFmpeg erhält UTF-8 (FFmpeg.AutoGen) | Getestet: Clip in „Prüfung Jürg ł“ gespeichert und dekodiert |
| Standard-Clip-Ordner nicht in OneDrive: liegt „Videos“ in OneDrive, dann `%USERPROFILE%\Videos\Cliply`; Hinweis in den Einstellungen, wenn man selbst einen OneDrive-Ordner wählt | Sonst würde jeder Clip hochgeladen (Cloud-Speicher, Upload-Bandbreite während des Spielens) |
| Keine nachzuinstallierenden Laufzeiten | Geprüft mit `ldd` über alle nativen DLLs: nur Windows-eigene Bibliotheken (kein VCRUNTIME140/MSVCP140) |
| Lizenztexte aller Komponenten in `licenses\` + Knopf in Info & Diagnose | Bei Weitergabe an Dritte erforderlich (GPL für FFmpeg, Apache 2.0, MIT, Microsoft-Lizenz) |
| Willkommens-Hinweis im Dashboard nur bei einer neuen Installation | Erklärt Hotkey, Sprachbefehl und Speicherort; bestehende Installationen sehen ihn nicht |
| Kein Konto, keine Cloud, keine Netzwerkverbindung | Jede Person hat nur ihre eigenen Clips auf ihrem eigenen PC |
| Installer: Bei einem Update sind „Mit Windows starten“ und Desktop-Verknüpfung wie bisher vorausgewählt (auch im stillen Modus `/S`; `/autostart`, `/noautostart`, `/desktop`, `/nodesktop` erzwingen) | Vorher schaltete ein Update den Autostart je nach Schalter ein oder aus, unabhängig von der Wahl der Person. Getestet: stilles Update ohne Schalter lässt Verknüpfung und Autostart unverändert |

## 17. Version 1.3: Datenschutz, Erkennung testen, Pause leert den Puffer

| Entscheidung | Begründung |
|---|---|
| Keine Transkripte mehr: `VoiceMatch` enthält nur Befehl, Sicherheit, Sprache, Verzögerung; das Protokoll und die Anzeige „Zuletzt verstanden“ mit erkannten Füllwörtern entfallen | Mit ~250 Füllwörtern ergab das fast vollständige Sätze („ich geh heute abend mit meine freunde essen …“) – im Log und in „Diagnose kopieren“ |
| **Erkennung testen** (60 s): Treffer und abgelehnte Treffer mit Sicherheit anzeigen, kein Clip | Die eigene Stimme/das eigene Headset ist der einzige verlässliche Test; synthetische Stimmen ersetzen ihn nicht |
| Ein-Wort-Befehle brauchen +5 Prozentpunkte Sicherheit | Einzelwörter tragen weniger Information; behebt „der Ball ist weg“ → „Fussball“ (75 %). Mittlere Empfindlichkeit jetzt 26/26 |
| Verworfen: Zweitprüfung unsicherer Treffer mit dem vollen Sprachmodell (ohne Grammatik) | Gemessen: das volle Modell erkennt seltene Ausdrücke selbst schlecht – „Fussball“ nie, „clip that“ im Satz oft nicht bestätigt (alle Treffer prüfen: 16/26), 0,5–1,4 s zusätzliche Verzögerung |
| Pause leert den Puffer (und beim Fortsetzen noch einmal für Pakete, die gerade kodiert wurden) | Die Zeitachse zählt Pausen nicht mit: Inhalte von vor der Pause wären nach dem Fortsetzen Teil des nächsten Clips gewesen, egal wie lange die Pause dauerte |
| Freigegebener Puffer-Speicher wird mit Nullen überschrieben | „Gelöscht“ heisst gelöscht, nicht nur unreferenziert (Kosten: ~0,3 ms je 4-MB-Block) |
| `WerSetFlags(NOHEAP)` beim Start | Windows-Fehlerberichte enthalten keinen Heap – dort liegen Bild- und Tondaten |
| „Diagnose kopieren“ anonymisiert (Profilpfad auch in JSON-Schreibweise, Benutzername) | Der Text ist zum Weitergeben gedacht |
| Gemessen: Netzwerk-Endpunkte und Schreibzugriffe des laufenden Prozesses | 0 Verbindungen; 0,3 KB in 30 s Aufnahme, 1,8 KB in 20 s mit Sprachbefehl (Protokollzeilen) |
| „Im Hintergrund starten“ nur aktiv, wenn „Mit Windows starten“ an ist; Beschreibungen erklären ob/wie | Die Einstellung wirkt nur beim Autostart (`--background`), das war nicht erkennbar |
| **Smart App Control** (Windows 11) blockiert das unsignierte Cliply 1.3.0 (CodeIntegrity-Ereignis 3077/3118), 1.0–1.2 liefen | Entscheidung per Cloud-Bewertung je Datei-Hash, keine Ausnahme pro App möglich. Kein Umgehungsversuch (z. B. so lange neu bauen, bis eine Version durchkommt). Lösungen: Signieren (Zertifikat aus dem Microsoft Trusted Root Program oder Trusted Signing) oder Smart App Control ausschalten – Entscheidung des Benutzers. Auf dem Testgerät läuft deshalb wieder 1.2.0 |

## 18. Updates in der App

| Entscheidung | Begründung |
|---|---|
| Quelle: GitHub-Releases (`releases/latest/download/latest.json`), Quellcode im selben öffentlichen Repository | Kostenlos, zuverlässig, feste URL für „neuste Version“; erfüllt die GPL-Pflicht (Quellcode) gleich mit |
| `latest.json` mit Version, Setup-URL, SHA-256, Grösse, Notizen – **signiert mit ECDSA P-256** (privater Schlüssel nur in `%APPDATA%\Cliply-Release`, öffentlicher in `UpdateKey.cs`) | Ohne Signatur könnte, wer das GitHub-Konto oder den Download übernimmt, Schadsoftware an alle Installationen verteilen. Getestet (Selbsttest `update`): manipuliertes Manifest, fremder Schlüssel, veränderte Datei, ältere Version → abgelehnt |
| Download nach `%LOCALAPPDATA%\Cliply\updates`, Prüfung von Grösse und SHA-256 während des Ladens; HTTPS Pflicht (HTTP nur für einen Test-Server auf 127.0.0.1) | Halb geladene oder veränderte Dateien werden nie gestartet |
| Prüfung höchstens alle 23 h (45 s nach dem Start, danach stündlich nachsehen, ob fällig), abschaltbar; Anfrage ohne Kennung, User-Agent nur „Cliply-Updater“ | Bequem, aber datensparsam – einzige Internetverbindung von Cliply |
| Installation über das Setup im Modus `/S /update`: alte Version → `Cliply.previous`, neue installieren, mit `--updated` starten, 12 s beobachten; bei Startverbot (Smart App Control) oder Sofort-Ende alte Version zurück und mit `--update-failed` starten | Ein Update darf nie ohne lauffähiges Cliply enden – besonders wichtig, weil unsignierte Versionen je nach Windows-Einstellung blockiert werden |
| Autostart und Desktop-Verknüpfung behalten beim Update ihren Zustand | Vorher setzte ein Update sie nach Schalter, unabhängig von der Wahl der Person |
| `CLIPLY_UPDATE_MANIFEST` (Umgebungsvariable) für einen Test mit lokalem Server | Updates vor dem Veröffentlichen testen; ungefährlich, weil die Signatur trotzdem geprüft wird |

Getestet: Selbsttest `update` (lokaler Server, Testschlüssel) 9/9; echtes Update 1.3.0 → 1.3.1 über `CLIPLY_UPDATE_MANIFEST`
mit dem echten Schlüssel (Fund → Download 291 MB → Setup → neue Version nach 8 s, Bestätigung nach 12 s, Sicherung
gelöscht); Rückfall mit `/simulatefail` (Exitcode 2, bisherige Version zurück, Start mit `--update-failed`); Update
1.2.0 → 1.3.0 mit eingeschaltetem Smart App Control (diesmal erlaubt). Gefunden und behoben: Das heruntergeladene
Setup blieb liegen, weil die neue Version es löschen wollte, während es noch lief – jetzt räumt sie 45 s nach dem Start auf.
