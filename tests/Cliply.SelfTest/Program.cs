using System.Diagnostics;
using Cliply.Core.Capture;
using Cliply.Core.Diagnostics;
using Cliply.Core.Engine;
using Cliply.Core.Interop;
using Cliply.Core.Media;
using Cliply.Core.Replay;

namespace Cliply.SelfTest;

internal static class Program
{
    private static string _outDir = "";

    private static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "all";
        _outDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "cliply-selftest");
        Directory.CreateDirectory(_outDir);
        Log.MinimumLevel = LogLevel.Debug;
        Log.Initialize(Path.Combine(_outDir, "logs"), echoToConsole: true);
        try
        {
            FFmpegRuntime.Initialize();
            Console.WriteLine($"== FFmpeg {FFmpegRuntime.Version}");
            switch (mode)
            {
                case "probe": Probe(); break;
                case "pattern": PatternTests(); break;
                case "live": LiveTest(args.Length > 2 ? int.Parse(args[2]) : 1440); break;
                case "all": Probe(); PatternTests(); LiveTest(1440); break;
                case "border": BorderTest(); break;
                case "engine": EngineTest().GetAwaiter().GetResult(); break;
                case "verify":
                    foreach (var r in EncoderProbe.Run(D3DContext.FindAdapterForMonitor(DisplayEnumerator.FindMonitor(null)!.Handle)))
                        Console.WriteLine($"   {(r.Usable ? "OK  " : r.Opened ? "BAD " : "n/a ")} {r.Label,-34} {r.Milliseconds,6:0} ms  {r.Error}");
                    break;
                case "shot": Screenshot(args.Length > 2 ? args[2] : Path.Combine(_outDir, "shot.png")); break;
                case "voice": VoiceTest(args.Length > 2 ? args[2] : _outDir, args.Length > 3 ? args[3] : "Medium"); break;
                case "streamdeck": StreamDeckTest(args[2]).GetAwaiter().GetResult(); break;
                case "voicepath": VoicePathTest(); break;
                case "update": UpdateTest().GetAwaiter().GetResult(); break;
                case "githubcheck":
                    {
                        // The real release on GitHub: manifest signature (built-in key) and setup download incl. SHA-256,
                        // as an installed 1.3.0 would do it – without installing anything.
                        var svc = new Cliply.Core.Updates.UpdateService(new Version(1, 3, 0), downloadFolder: Path.Combine(_outDir, "downloads"));
                        var sw = Stopwatch.StartNew();
                        var m = svc.CheckAsync().GetAwaiter().GetResult();
                        Console.WriteLine($"   check: {(m != null ? $"version {m.Version} offered, signature OK" : $"nothing offered – {svc.State} {svc.Error}")} ({sw.ElapsedMilliseconds} ms)");
                        if (m != null)
                        {
                            sw.Restart();
                            string path = svc.DownloadAsync(m).GetAwaiter().GetResult();
                            Console.WriteLine($"   download: {new FileInfo(path).Length / 1024 / 1024} MB, size and SHA-256 verified ({sw.Elapsed.TotalSeconds:F0} s)");
                            File.Delete(path);
                        }
                    }
                    break;
                case "serve":
                    {
                        // serve <dir> <seconds> <port>: serves the files of a folder on 127.0.0.1 (local update test)
                        var served = Directory.GetFiles(args[2]).ToDictionary(f => "/" + Path.GetFileName(f), File.ReadAllBytes);
                        using var server = new TestHttpServer(served, int.Parse(args[4]));
                        Console.WriteLine($"   serving {served.Count} files on http://127.0.0.1:{server.Port}/ for {args[3]} s");
                        Thread.Sleep(TimeSpan.FromSeconds(int.Parse(args[3])));
                    }
                    break;
                case "anonymize":
                    {
                        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                        string sample = $"ClipsFolder: {profile}\\Videos\\Cliply | json: \"{profile.Replace("\\", "\\\\")}\\\\Videos\" | " +
                                        $"pipe Cliply.Control.{Environment.UserName} | upper {profile.ToUpperInvariant()}\\X";
                        string result = Cliply.Core.Diagnostics.Anonymizer.Apply(sample);
                        bool leaked = result.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase);
                        Console.WriteLine($"   anonymized: {result}");
                        Console.WriteLine($"   user name still present: {leaked} -> {(leaked ? "FAIL" : "PASS")}");
                    }
                    break;
                case "folders":
                    {
                        // Default clip folder must never be a OneDrive folder (clips would be uploaded)
                        var S = typeof(Cliply.Core.Settings.StorageSettings);
                        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                        Console.WriteLine($"   MyVideos={videos} inOneDrive={Cliply.Core.Settings.StorageSettings.IsInOneDrive(videos)} default={Cliply.Core.Settings.StorageSettings.DefaultClipsFolder}");
                        foreach (var v in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
                        {
                            string? root = Environment.GetEnvironmentVariable(v);
                            if (string.IsNullOrEmpty(root)) continue;
                            Console.WriteLine($"   {v}: '{root}\\Videos' inOneDrive={Cliply.Core.Settings.StorageSettings.IsInOneDrive(root + "\\Videos")}, '{root}' itself={Cliply.Core.Settings.StorageSettings.IsInOneDrive(root)}, '{root}-Backup\\x'={Cliply.Core.Settings.StorageSettings.IsInOneDrive(root + "-Backup\\x")}");
                        }
                        // simulate Windows backing up "Videos" to OneDrive
                        string fakeRoot = Path.GetDirectoryName(videos)!;
                        Environment.SetEnvironmentVariable("OneDrive", fakeRoot);
                        Console.WriteLine($"   simulated OneDrive='{fakeRoot}': inOneDrive={Cliply.Core.Settings.StorageSettings.IsInOneDrive(videos)} default={Cliply.Core.Settings.StorageSettings.DefaultClipsFolder}");
                    }
                    break;
                case "grammar":
                    {
                        // Experiment: how grammar structure influences sound-alikes ("click that" vs "clip that")
                        Vosk.Vosk.SetLogLevel(-1);
                        using var model = new Vosk.Model(Path.Combine(Cliply.Core.Voice.SpeechModels.Directory, "model-en"));
                        foreach (var w in new[] { "click", "clean", "flick", "clip", "clips" }) Console.WriteLine($"   FindWord({w}) = {model.FindWord(w)}");
                        string fill = "\"button\", \"and\", \"guy\", \"then\", \"kill\", \"one\", \"i\", \"the\", \"wall\", \"was\", \"old\", \"so\", \"up\", \"flick\", \"clean\", \"oh\", \"my\", \"god\", \"what\", \"a\", \"shot\", \"[unk]\"";
                        var grammars = new[]
                        {
                            ("phrase entry, no click", $"[\"clip that\", \"that\", {fill}]"),
                            ("phrase entry + click word", $"[\"clip that\", \"click\", \"that\", {fill}]"),
                            ("split words + click word", $"[\"clip\", \"click\", \"that\", {fill}]"),
                            ("phrase entry + 'click that' entry", $"[\"clip that\", \"click that\", \"click\", \"that\", {fill}]"),
                        };
                        foreach (var (label, grammar) in grammars)
                        {
                            Console.WriteLine($"   -- {label}");
                            foreach (var sample in new[] { "neg_en_similar", "pos_en_clip_that", "pos_en_sentence" })
                            {
                                var bytes = File.ReadAllBytes(Path.Combine(args[2], sample + ".wav"));
                                var pcm = new short[(bytes.Length - 44) / 2 + 9600];
                                Buffer.BlockCopy(bytes, 44, pcm, 0, bytes.Length - 44);
                                using var rec = new Vosk.VoskRecognizer(model, 16000f, grammar);
                                rec.SetWords(true);
                                var parts = new List<string>();
                                void Add(string json)
                                {
                                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                                    if (doc.RootElement.TryGetProperty("result", out var ws))
                                        parts.Add(string.Join(" ", ws.EnumerateArray().Select(x => $"{x.GetProperty("word").GetString()}({x.GetProperty("conf").GetDouble():F2})")));
                                }
                                for (int i = 0; i < pcm.Length; i += 1600) if (rec.AcceptWaveform(pcm[i..Math.Min(pcm.Length, i + 1600)], Math.Min(1600, pcm.Length - i))) Add(rec.Result());
                                Add(rec.FinalResult());
                                Console.WriteLine($"      {sample,-17} {string.Join(" | ", parts)}");
                            }
                        }
                    }
                    break;
                case "voicemem":
                    {
                        var p0 = Process.GetCurrentProcess(); long m0 = p0.PrivateMemorySize64; long w0 = p0.WorkingSet64;
                        Vosk.Vosk.SetLogLevel(-1);
                        var dummy = new Vosk.VoskRecognizer(new Vosk.Model(Path.Combine(Cliply.Core.Voice.SpeechModels.Directory, "model-en")), 16000f, "[\"clip that\", \"[unk]\"]");
                        var p1 = Process.GetCurrentProcess(); long m1 = p1.PrivateMemorySize64;
                        Console.WriteLine($"   en model + tiny grammar recognizer: commit +{(m1 - m0) / 1024 / 1024} MB, working set +{(p1.WorkingSet64 - w0) / 1024 / 1024} MB");
                        var free = new Vosk.VoskRecognizer(new Vosk.Model(Path.Combine(Cliply.Core.Voice.SpeechModels.Directory, "model-de")), 16000f);
                        Console.WriteLine($"   de model + free recognizer: +{(Process.GetCurrentProcess().PrivateMemorySize64 - m1) / 1024 / 1024} MB");
                    }
                    foreach (var phrase in new[] { "Clip that", "Fussball" })
                    {
                        GC.Collect();
                        long before = Process.GetCurrentProcess().PrivateMemorySize64;
                        var l = new Cliply.Core.Voice.VoiceCommandListener(new Cliply.Core.Settings.VoiceSettings { Phrases = [phrase] });
                        Console.WriteLine($"   \"{phrase}\" ({l.Phrases[0].LanguageName}): +{(Process.GetCurrentProcess().PrivateMemorySize64 - before) / 1024 / 1024} MB");
                    }
                    break;
                default: Console.WriteLine("modes: probe | pattern | live | all"); return 2;
            }
            Log.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL: " + ex);
            Log.Flush();
            return 1;
        }
    }

    // ------------------------------------------------------------------ probe

    private static void Probe()
    {
        Console.WriteLine("== Adapters");
        foreach (var a in D3DContext.EnumerateAdapters()) Console.WriteLine($"   {a}");
        Console.WriteLine("== Monitors");
        foreach (var m in DisplayEnumerator.GetMonitors()) Console.WriteLine($"   {m.DisplayLabel} [{m.DeviceName}]");
        Console.WriteLine($"== WGC supported: {WgcCaptureSource.IsSupported}");

        using var d3d = D3DContext.Create(null);
        Console.WriteLine("== Encoder probe (1280x720@30, H.264 / HEVC)");
        foreach (var def in EncoderCatalog.All)
        {
            foreach (var codec in new[] { VideoCodec.H264, VideoCodec.HEVC })
            {
                foreach (bool d3d11 in def.SupportsD3D11Input ? new[] { true, false } : new[] { false })
                {
                    var s = new VideoEncoderSettings(def, codec, 1280, 720, 30, 8_000_000, QualityPreset.Balanced, d3d11);
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        using var enc = VideoEncoder.Open(s, d3d);
                        Console.WriteLine($"   OK    {s}  ({sw.ElapsedMilliseconds} ms, extradata {enc.Format.ExtraData.Length} B)");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"   FAIL  {s}: {ex.Message.Split('\n')[0]}");
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------ synthetic pipeline

    private static void PatternTests()
    {
        using var d3d = D3DContext.Create(null);
        var configs = new List<VideoEncoderSettings>();
        foreach (var def in EncoderCatalog.All)
        {
            foreach (bool d3d11 in def.SupportsD3D11Input ? new[] { true, false } : new[] { false })
                configs.Add(new VideoEncoderSettings(def, VideoCodec.H264, 1280, 720, 60, 10_000_000, QualityPreset.Balanced, d3d11));
        }
        configs.Add(new VideoEncoderSettings(EncoderCatalog.Qsv, VideoCodec.HEVC, 1280, 720, 60, 8_000_000, QualityPreset.Balanced, false));
        configs.Add(new VideoEncoderSettings(EncoderCatalog.MediaFoundation, VideoCodec.HEVC, 1280, 720, 60, 8_000_000, QualityPreset.Balanced, true));
        configs.Add(new VideoEncoderSettings(EncoderCatalog.Software, VideoCodec.HEVC, 1280, 720, 60, 8_000_000, QualityPreset.Performance, false));

        foreach (var cfg in configs)
        {
            Console.WriteLine($"== Pattern pipeline: {cfg}");
            VideoEncoder? enc;
            try { enc = VideoEncoder.Open(cfg, d3d); }
            catch (Exception ex) { Console.WriteLine($"   skipped (encoder unavailable: {ex.Message.Split('\n')[0]})"); continue; }

            using (enc)
            {
                var buffer = new ReplayBuffer();
                buffer.Reset([enc.Format]);
                buffer.SetRetention(TimeSpan.FromSeconds(2));
                var timeline = new Timeline();
                using var source = new TestPatternSource(d3d, 1600, 900); // different aspect handled by letterbox? same 16:9
                using var converter = new FrameConverter(d3d, cfg.Width, cfg.Height, cfg.Fps);
                using var pipeline = new VideoPipeline(d3d, source, converter, enc, buffer, timeline, cfg.Fps);
                pipeline.Start();
                Thread.Sleep(3500);
                long endUs = timeline.NowUs;
                Thread.Sleep(150);
                var stats = buffer.GetStats();
                Console.WriteLine($"   encoded {pipeline.FramesEncoded} frames, skipped {pipeline.FramesSkipped}, avg {pipeline.AverageEncodeMs:F2} ms, buffer {stats.BufferedDurationUs / 1e6:F2}s / {stats.Bytes / 1024} KB");
                using (var snap = buffer.CreateSnapshot(endUs, 2_000_000))
                {
                    if (snap == null) { Console.WriteLine("   FAIL: no snapshot"); continue; }
                    string file = Path.Combine(_outDir, $"pattern_{cfg.Encoder.Kind}_{(cfg.UseD3D11 ? "d3d11" : "sysmem")}_{cfg.Codec}.mp4");
                    var res = ClipMuxer.Write(snap, file, ClipContainer.Mp4, new ClipMetadata("Pattern", "SelfTest", DateTime.UtcNow));
                    Console.WriteLine($"   wrote {Path.GetFileName(file)}: {res.VideoFrames} frames, {res.Bytes / 1024} KB, snapshot {snap.DurationSeconds:F2}s");
                    Verify(file);
                }
                pipeline.Stop();
            }
        }
    }

    // ------------------------------------------------------------------ full engine + global hotkey

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    private static void PressHotkey(Cliply.Core.Hotkeys.HotkeyGesture g)
    {
        var mods = new List<byte>();
        if ((g.Modifiers & Native.MOD_CONTROL) != 0) mods.Add(0x11);
        if ((g.Modifiers & Native.MOD_ALT) != 0) mods.Add(0x12);
        if ((g.Modifiers & Native.MOD_SHIFT) != 0) mods.Add(0x10);
        foreach (var m in mods) keybd_event(m, 0, 0, UIntPtr.Zero);
        keybd_event((byte)g.Key, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        keybd_event((byte)g.Key, 0, 2, UIntPtr.Zero);
        foreach (var m in Enumerable.Reverse(mods)) keybd_event(m, 0, 2, UIntPtr.Zero);
    }

    private static async Task EngineTest()
    {
        string clips = Path.Combine(_outDir, "clips");
        if (Directory.Exists(clips)) Directory.Delete(clips, true);
        var store = new Cliply.Core.Settings.SettingsStore(Path.Combine(_outDir, "settings-test.json"));
        store.Update(s =>
        {
            s.Storage.ClipsFolder = clips;
            s.Capture.ClipLengthSeconds = 10;
            s.Audio.SystemEnabled = true;
            s.Audio.MicEnabled = false;
            s.Hotkeys.SaveClip = "Ctrl+Alt+Shift+F11";
            s.Hotkeys.TogglePause = "Ctrl+Alt+Shift+F7";
            s.Hotkeys.CycleClipLength = "";
        });
        using var engine = new RecordingEngine(store);
        var saved = new List<ClipSavedInfo>();
        engine.ClipSaved += c => { lock (saved) saved.Add(c); Console.WriteLine($"   ClipSaved: {Path.GetFileName(c.Path)} {c.DurationSeconds:F1}s {c.Width}x{c.Height}@{c.Fps} {c.Bytes / 1024} KB"); };
        engine.ClipSaveFailed += m => Console.WriteLine($"   ClipSaveFailed: {m}");
        engine.Notice += m => Console.WriteLine($"   Notice: {m}");

        using var window = new Cliply.Core.Platform.MessageWindow();
        using var hotkeys = new Cliply.Core.Hotkeys.HotkeyManager(window);
        hotkeys.Pressed += a =>
        {
            if (a == Cliply.Core.Hotkeys.HotkeyAction.SaveClip) _ = engine.SaveClipAsync();
            if (a == Cliply.Core.Hotkeys.HotkeyAction.TogglePause) engine.TogglePause();
        };
        foreach (var r in hotkeys.Apply(store.Current.Hotkeys)) Console.WriteLine($"   hotkey {r.Action}: {(r.Gesture.IsEmpty ? "-" : r.Gesture.ToDisplayString())} {(r.Success ? "OK" : "FAILED " + r.Error)}");

        await engine.StartAsync();
        var st = engine.GetStatus();
        Console.WriteLine($"   state={st.State} {st.Width}x{st.Height}@{st.Fps} {st.Encoder} hw={st.HardwareEncoder} zeroCopy={st.ZeroCopy} backend={st.Backend} audioTracks={st.AudioTracks} sys='{st.SystemAudioDevice}' err={st.Error}");
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(1000);
            st = engine.GetStatus();
            if (i % 3 == 2) Console.WriteLine($"   t={i + 1}s buffer={st.BufferedSeconds:F1}s frames={st.FramesEncoded} skipped={st.FramesSkipped} enc={st.EncodeMs:F1}ms sysPeak={st.SystemPeak:F2} dev='{st.SystemAudioDevice}'");
        }

        // A/V sync probe: a 1 s tone starts exactly 4.0 s before the save hotkey.
        long onsetPacket = 0, onsetArrival = 0;
        Cliply.Core.Audio.WasapiSource.OnsetProbe = (pkt, arr) => { if (onsetPacket == 0) { onsetPacket = pkt; onsetArrival = arr; } };
        var toneStart = Stopwatch.GetTimestamp();
        Cliply.Core.Platform.SoundEffects.Play(Cliply.Core.Platform.SoundEffects.ToWav(Cliply.Core.Platform.SoundEffects.Tone(1.0, 880, 0.3)));
        await Task.Delay(1500);
        Console.WriteLine($"   PlaySound→loopback onset: packet QPC {(onsetPacket - toneStart) * 1000.0 / Stopwatch.Frequency:F1} ms after PlaySound call, delivered {(onsetArrival - toneStart) * 1000.0 / Stopwatch.Frequency:F1} ms after");
        await Task.Delay(-1500 + 1500);
        await Task.Delay(4000);
        var saveKey = Cliply.Core.Hotkeys.HotkeyGesture.Parse(store.Current.Hotkeys.SaveClip);
        Console.WriteLine("   pressing save hotkey ...");
        double toneBeforeSave = (Stopwatch.GetTimestamp() - toneStart) / (double)Stopwatch.Frequency;
        PressHotkey(saveKey);
        await WaitFor(() => saved.Count >= 1, 5000);
        if (saved.Count >= 1)
        {
            double clipDur = double.Parse(Run("ffprobe", $"-v error -select_streams v:0 -show_entries stream=duration -of csv=p=0 \"{saved[0].Path}\"").Trim(), System.Globalization.CultureInfo.InvariantCulture);
            string sd = Run("ffmpeg", $"-v info -nostats -i \"{saved[0].Path}\" -map 0:a:0 -af silencedetect=noise=-30dB:d=0.2 -f null -");
            var ends = sd.Split('\n').Where(l => l.Contains("silence_end")).Select(l => l[(l.IndexOf("silence_end:") + 12)..].Split('|')[0].Trim()).ToList();
            Console.WriteLine($"   A/V sync: expected tone start at {clipDur - toneBeforeSave:F3}s (clip {clipDur:F3}s, tone {toneBeforeSave:F3}s before hotkey); detected silence_end at: {string.Join(", ", ends)}");
        }

        Console.WriteLine("   pause via hotkey, wait 3 s, resume, wait 4 s, save via hotkey");
        var pauseKey = Cliply.Core.Hotkeys.HotkeyGesture.Parse(store.Current.Hotkeys.TogglePause);
        PressHotkey(pauseKey);
        await Task.Delay(500);
        Console.WriteLine($"   state after pause hotkey: {engine.State}, buffered while paused: {engine.GetStatus().BufferedSeconds:F1} s (expected 0 – cleared on pause)");
        await Task.Delay(2500);
        PressHotkey(pauseKey);
        await Task.Delay(500);
        Console.WriteLine($"   state after resume hotkey: {engine.State}");
        await Task.Delay(3500);
        PressHotkey(saveKey);
        await WaitFor(() => saved.Count >= 2, 5000);
        if (saved.Count >= 2)
            Console.WriteLine($"   clip after resume: {saved[1].DurationSeconds:F1} s (expected ≈ 4 s: only footage after the pause)");

        Console.WriteLine("   change clip length to 5 s and save directly");
        engine.SetClipLength(5);
        await engine.SaveClipAsync();
        st = engine.GetStatus();
        Console.WriteLine($"   final: state={st.State} frames={st.FramesEncoded} skipped={st.FramesSkipped} clips={st.ClipsSavedThisSession}");
        await engine.StopAsync();
        Console.WriteLine($"   stopped: {engine.State}");

        foreach (var c in saved)
        {
            Verify(c.Path);
            var vol = Run("ffmpeg", $"-v info -nostats -i \"{c.Path}\" -map 0:a:0 -af volumedetect -f null -").Split('\n').FirstOrDefault(l => l.Contains("mean_volume"));
            Console.WriteLine("   audio: " + (vol?.Trim() ?? "(no audio stream)"));
        }
        if (saved.Count > 0)
        {
            string av = Run("ffprobe", $"-v error -show_entries stream=index,codec_type,codec_name,start_time,duration -of compact \"{saved[0].Path}\"");
            Console.WriteLine("   streams: " + av.Replace("\r", "").Replace("\n", " | "));
        }
    }

    private static async Task WaitFor(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(50);
        if (!condition()) Console.WriteLine("   TIMEOUT waiting for condition");
    }

    // ------------------------------------------------------------------ Stream Deck simulator (plays the Elgato app)

    private static async Task StreamDeckTest(string pluginExe)
    {
        var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
        Console.WriteLine($"   simulated Stream Deck on ws://127.0.0.1:{port}");
        string? Pipe(string cmd) => Cliply.Core.Platform.CommandServer.Send(cmd, 20000);
        var before = System.Text.Json.Nodes.JsonNode.Parse(Pipe("status") ?? throw new InvalidOperationException("Cliply is not running"))!;
        int origLength = before["clipLength"]!.GetValue<int>();
        bool origVoice = before["voice"]!.GetValue<bool>();
        Console.WriteLine($"   Cliply status before: {before.ToJsonString()}");

        var plugin = Process.Start(new ProcessStartInfo(pluginExe, $"-port {port} -pluginUUID TEST-UUID -registerEvent registerPlugin -info {{}}") { UseShellExecute = false })!;
        using var client = await tcp.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var stream = client.GetStream();
        // --- minimal WebSocket server handshake
        var reader = new StreamReader(stream, System.Text.Encoding.ASCII, false, 1024, leaveOpen: true);
        string? key = null;
        for (string? line = await reader.ReadLineAsync(); !string.IsNullOrEmpty(line); line = await reader.ReadLineAsync())
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)) key = line[18..].Trim();
        string accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var resp = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
        await stream.WriteAsync(resp);
        using var ws = System.Net.WebSockets.WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30));

        var received = new System.Collections.Concurrent.ConcurrentQueue<System.Text.Json.Nodes.JsonNode>();
        var recvTask = Task.Run(async () =>
        {
            var buf = new byte[8192];
            var ms = new MemoryStream();
            while (ws.State == System.Net.WebSockets.WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                ms.Write(buf, 0, r.Count);
                if (!r.EndOfMessage) continue;
                var node = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Encoding.UTF8.GetString(ms.ToArray()))!;
                ms.SetLength(0);
                received.Enqueue(node);
            }
        });
        async Task Send(object o) => await ws.SendAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(o), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
        async Task<List<System.Text.Json.Nodes.JsonNode>> Collect(int ms)
        {
            await Task.Delay(ms);
            var list = new List<System.Text.Json.Nodes.JsonNode>();
            while (received.TryDequeue(out var n)) list.Add(n);
            return list;
        }
        string Describe(IEnumerable<System.Text.Json.Nodes.JsonNode> msgs) => string.Join("; ", msgs.Select(m =>
            $"{m["event"]}({m["context"]}{(m["payload"] is { } p ? " " + p.ToJsonString() : "")})"));

        var reg = (await Collect(1500)).FirstOrDefault();
        Console.WriteLine($"   {(reg?["event"]?.ToString() == "registerPlugin" && reg["uuid"]?.ToString() == "TEST-UUID" ? "PASS" : "FAIL")} registration: {reg?.ToJsonString()}");

        string[] actions = ["save", "pause", "length", "voice", "record"];
        foreach (var a in actions)
            await Send(new { @event = "willAppear", action = "com.cliply.streamdeck." + a, context = "ctx-" + a, device = "DEV", payload = new { settings = new { }, state = 0 } });
        var appear = await Collect(2500);
        Console.WriteLine($"   key states after willAppear: {Describe(appear)}");

        async Task Press(string a, int waitMs = 2000)
        {
            await Send(new { @event = "keyDown", action = "com.cliply.streamdeck." + a, context = "ctx-" + a, device = "DEV", payload = new { settings = new { }, state = 0 } });
            var msgs = await Collect(waitMs);
            Console.WriteLine($"   keyDown {a,-7} → {Describe(msgs)}");
        }
        var clipsBefore = Directory.GetFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Cliply"), "*.mp4").ToHashSet();
        await Press("save", 3000);
        var newClips = Directory.GetFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Cliply"), "*.mp4").Where(f => !clipsBefore.Contains(f)).ToList();
        Console.WriteLine($"   {(newClips.Count == 1 ? "PASS" : "FAIL")} clip created by Stream Deck key: {string.Join(", ", newClips.Select(Path.GetFileName))}");
        await Press("length");
        await Press("pause");
        Console.WriteLine($"   Cliply state after pause key: {System.Text.Json.Nodes.JsonNode.Parse(Pipe("status")!)!["state"]}");
        await Press("pause");
        await Press("voice");
        Console.WriteLine($"   Cliply voice after voice key: {System.Text.Json.Nodes.JsonNode.Parse(Pipe("status")!)!["voice"]}");
        await Press("voice");

        // restore the user's settings and remove the test clip
        Pipe($"length {origLength}");
        Pipe(origVoice ? "voice-on" : "voice-off");
        foreach (var f in newClips) { try { File.Delete(f); } catch { } }
        await ws.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        bool exited = plugin.WaitForExit(5000);
        Console.WriteLine($"   plugin exited after disconnect: {exited} (code {(exited ? plugin.ExitCode : -1)})");
        if (!exited) plugin.Kill();
        tcp.Stop();
    }

    // ------------------------------------------------------------------ voice commands (synthetic speech samples)

    private static void VoiceTest(string sampleDir, string sensitivity)
    {
        var settings = new Cliply.Core.Settings.VoiceSettings
        {
            Enabled = true,
            Phrases = ["Clip that", "Fussball", "Unbekanntwortxyz"],
            Sensitivity = Enum.Parse<Cliply.Core.Settings.VoiceSensitivity>(sensitivity),
            CooldownSeconds = 0, // every trigger counts, so a double trigger would show up as a failure
        };
        var proc = Process.GetCurrentProcess();
        long memBefore = proc.PrivateMemorySize64;
        var sw = Stopwatch.StartNew();
        using var listener = new Cliply.Core.Voice.VoiceCommandListener(settings);
        Console.WriteLine($"   models loaded in {sw.ElapsedMilliseconds} ms, +{(Process.GetCurrentProcess().PrivateMemorySize64 - memBefore) / 1024 / 1024} MB");
        foreach (var p in listener.Phrases)
            Console.WriteLine($"   phrase \"{p.Phrase}\": {(p.Supported ? "OK (" + p.LanguageName + ")" : "not supported – " + p.Problem)}");

        var expected = File.ReadAllLines(Path.Combine(sampleDir, "expected.txt")).Select(l => l.Split('|')).ToDictionary(a => a[0], a => a[1]);
        int pass = 0, fail = 0, infoPass = 0, infoFail = 0;
        double audioSeconds = 0, cpuMs = 0;
        var delays = new List<double>();
        foreach (var (name, expect) in expected)
        {
            var bytes = File.ReadAllBytes(Path.Combine(sampleDir, name + ".wav"));
            var pcm = new short[(bytes.Length - 44) / 2];
            Buffer.BlockCopy(bytes, 44, pcm, 0, pcm.Length * 2);
            // counted: clean + headset (boom mic close to the mouth, keyboard ~25 dB below the voice);
            // informational: laptop microphone right next to a loud keyboard, and the old behaviour without early detection
            var runs = new List<(string Label, short[] Audio, bool Early, bool Counted)>
            {
                ("clean", pcm, true, true),
                ("headset + keyboard", AddKeyboardNoise(pcm, hiss: 200, click: 1500), true, true),
                ("laptop mic + keyboard", AddKeyboardNoise(pcm, hiss: 600, click: 8000), true, false),
            };
            if (name.StartsWith("cont_")) runs.Add(("clean, no early detection", pcm, false, false));
            foreach (var (label, audio, early, counted) in runs)
            {
                listener.EarlyDetection = early;
                var (hits, rejected, ms) = RunVoice(listener, audio);
                cpuMs += ms;
                audioSeconds += audio.Length / 16000.0 + 0.6;
                string got = hits.Count > 0 ? Cliply.Core.Voice.SpeechModels.Normalize(hits[0].Phrase) : "";
                bool ok = expect.Length == 0
                    ? hits.Count == 0
                    : hits.Count == 1 && (Cliply.Core.Voice.SpeechModels.Variants(got, "de").Contains(expect) || got == expect);
                if (counted)
                {
                    if (ok) pass++; else fail++;
                    if (ok && expect.Length > 0) delays.Add(hits[0].DelaySeconds);
                }
                else if (ok) infoPass++; else infoFail++;
                static string Fmt(Cliply.Core.Voice.VoiceMatch h) => $"{h.Phrase} {h.Confidence:P0} +{h.DelaySeconds:F1}s";
                Console.WriteLine($"   {(ok ? "PASS" : "FAIL")}{(counted ? " " : "*")} {name,-16} {label,-26} expected=\"{expect}\" triggered=\"{string.Join(", ", hits.Select(Fmt))}\" too unclear=\"{string.Join(", ", rejected.Select(Fmt))}\"");
            }
        }
        listener.EarlyDetection = true;
        Console.WriteLine($"   result: {pass} passed, {fail} failed (clean + headset); informational (*): {infoPass} passed, {infoFail} failed; " +
                          $"delay after the phrase: avg {(delays.Count > 0 ? delays.Average() : 0):F2} s, max {(delays.Count > 0 ? delays.Max() : 0):F2} s; " +
                          $"processing {cpuMs / 1000 / audioSeconds:F3}x real time ({cpuMs:F0} ms for {audioSeconds:F1} s audio)");
    }

    private static (List<Cliply.Core.Voice.VoiceMatch> Hits, List<Cliply.Core.Voice.VoiceMatch> Rejected, double Ms) RunVoice(Cliply.Core.Voice.VoiceCommandListener listener, short[] pcm)
    {
        // add 0.6 s of silence so the end of the utterance is detected like in real use
        var padded = new short[pcm.Length + 9600];
        Array.Copy(pcm, padded, pcm.Length);
        var hits = new List<Cliply.Core.Voice.VoiceMatch>();
        var rejected = new List<Cliply.Core.Voice.VoiceMatch>();
        Action<Cliply.Core.Voice.VoiceMatch> onHit = m => { lock (hits) hits.Add(m); };
        Action<Cliply.Core.Voice.VoiceMatch> onRejected = m => { lock (rejected) rejected.Add(m); };
        listener.Recognized += onHit;
        listener.Rejected += onRejected;
        var t0 = Stopwatch.StartNew();
        for (int i = 0; i < padded.Length; i += 160) // 10 ms packets like the WASAPI microphone capture
        {
            int n = Math.Min(160, padded.Length - i);
            var chunk = new short[n];
            Array.Copy(padded, i, chunk, 0, n);
            listener.Feed(chunk, n);
        }
        listener.Flush();
        double ms = t0.Elapsed.TotalMilliseconds;
        listener.Recognized -= onHit;
        listener.Rejected -= onRejected;
        return (hits, rejected, ms);
    }

    /// <summary>Background hiss plus a keyboard/mouse click every 150 ms (amplitudes in 16-bit sample units).</summary>
    private static short[] AddKeyboardNoise(short[] pcm, double hiss, double click)
    {
        var rnd = new Random(42);
        var result = new short[pcm.Length];
        for (int i = 0; i < pcm.Length; i++)
        {
            double noise = (rnd.NextDouble() + rnd.NextDouble() + rnd.NextDouble() - 1.5) * hiss;
            int pos = i % 2400;
            if (pos < 80) noise += (rnd.NextDouble() - 0.5) * click * (1 - pos / 80.0);
            result[i] = (short)Math.Clamp(pcm[i] + noise, short.MinValue, short.MaxValue);
        }
        return result;
    }

    // ------------------------------------------------------------------ in-app update (local test server, test key)

    private static async Task UpdateTest()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        using var foreignKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        string publicKey = key.ExportSubjectPublicKeyInfoPem();
        var files = new Dictionary<string, byte[]>();
        using var server = new TestHttpServer(files);
        string baseUrl = $"http://127.0.0.1:{server.Port}";
        string downloads = Path.Combine(_outDir, "downloads");
        var setup = new byte[3_000_000];
        new Random(1).NextBytes(setup);
        files["/setup.exe"] = setup;
        var current = new Version(1, 3, 0);
        int pass = 0, fail = 0;
        void Expect(string name, bool ok, string detail) { if (ok) pass++; else fail++; Console.WriteLine($"   {(ok ? "PASS" : "FAIL")} {name}: {detail}"); }
        Cliply.Core.Updates.UpdateService Service() => new(current, baseUrl + "/latest.json", publicKey, downloads);
        void Publish(string version, System.Security.Cryptography.ECDsa signer, Action<Cliply.Core.Updates.UpdateManifest>? tamper = null)
        {
            var m = new Cliply.Core.Updates.UpdateManifest
            {
                Version = version, Url = baseUrl + "/setup.exe", Size = setup.Length, Notes = "Testversion",
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(setup)).ToLowerInvariant(),
            };
            m.Sign(signer);
            tamper?.Invoke(m);
            lock (files) files["/latest.json"] = System.Text.Encoding.UTF8.GetBytes(m.ToJson());
        }

        Publish("1.3.1", key);
        var svc = Service();
        var found = await svc.CheckAsync();
        Expect("newer, correctly signed version is offered", found?.Version == "1.3.1", $"state={svc.State} {svc.Error}");
        if (found != null)
        {
            string path = await svc.DownloadAsync(found);
            Expect("download verified (size + SHA-256)", File.ReadAllBytes(path).AsSpan().SequenceEqual(setup), Path.GetFileName(path));
        }

        Publish("1.3.0", key);
        svc = Service();
        Expect("same version -> up to date", await svc.CheckAsync() == null && svc.State == Cliply.Core.Updates.UpdateState.UpToDate, $"state={svc.State}");

        Publish("1.2.9", key);
        svc = Service();
        Expect("older version (downgrade) is ignored", await svc.CheckAsync() == null && svc.State == Cliply.Core.Updates.UpdateState.UpToDate, $"state={svc.State}");

        Publish("1.3.1", key, m => m.Url = baseUrl + "/other.exe");
        svc = Service();
        Expect("manifest changed after signing is rejected", await svc.CheckAsync() == null && svc.State == Cliply.Core.Updates.UpdateState.Error, svc.Error ?? "");

        Publish("1.3.1", foreignKey);
        svc = Service();
        Expect("manifest signed with another key is rejected", await svc.CheckAsync() == null && svc.State == Cliply.Core.Updates.UpdateState.Error, svc.Error ?? "");

        Publish("1.3.1", key);
        var tampered = (byte[])setup.Clone();
        tampered[123_456] ^= 0xFF;
        lock (files) files["/setup.exe"] = tampered;
        svc = Service();
        string? error = null;
        var m5 = await svc.CheckAsync();
        foreach (var f in Directory.Exists(downloads) ? Directory.GetFiles(downloads) : []) File.Delete(f);
        try { if (m5 != null) await svc.DownloadAsync(m5); } catch (Cliply.Core.Updates.UpdateException ex) { error = ex.Message; }
        bool leftovers = Directory.Exists(downloads) && Directory.GetFiles(downloads).Length > 0;
        Expect("manipulated setup file is rejected and deleted", error != null && !leftovers, error ?? "was accepted!");
        lock (files) files["/setup.exe"] = setup;

        lock (files) files.Remove("/latest.json");
        svc = Service();
        Expect("no release published yet", await svc.CheckAsync() == null && svc.State == Cliply.Core.Updates.UpdateState.Error, svc.Error ?? "");

        // The real release key (outside the project) must match the public key built into Cliply.
        string releaseKey = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cliply-Release", "update-signing-key.pem");
        if (File.Exists(releaseKey))
        {
            using var real = System.Security.Cryptography.ECDsa.Create();
            real.ImportFromPem(File.ReadAllText(releaseKey));
            var probe = new Cliply.Core.Updates.UpdateManifest { Version = "9.9.9", Url = "https://example.invalid/x.exe", Sha256 = new string('0', 64), Size = 1 };
            probe.Sign(real);
            Expect("release key matches the key built into Cliply", probe.VerifySignature(Cliply.Core.Updates.UpdateKey.PublicKeyPem), "");
        }
        Console.WriteLine($"   result: {pass} passed, {fail} failed");
    }

    /// <summary>Minimal HTTP/1.1 file server on 127.0.0.1 for the update test (no admin rights or URL ACL needed).</summary>
    private sealed class TestHttpServer : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener;
        private readonly Dictionary<string, byte[]> _files;
        private readonly CancellationTokenSource _cts = new();
        public int Port { get; }

        public TestHttpServer(Dictionary<string, byte[]> files, int port = 0)
        {
            _listener = new(System.Net.IPAddress.Loopback, port);
            _files = files;
            _listener.Start();
            Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, false, 4096, leaveOpen: true);
                        string? request = await reader.ReadLineAsync();
                        while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                        string path = request?.Split(' ').ElementAtOrDefault(1) ?? "/";
                        byte[]? body;
                        lock (_files) _files.TryGetValue(path, out body);
                        string head = body != null
                            ? $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n"
                            : "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head));
                        if (body != null) await stream.WriteAsync(body);
                    }
                });
            }
        }

        public void Dispose() { _cts.Cancel(); _listener.Stop(); }
    }

    /// <summary>Speech model in a folder with characters outside the ANSI code page (e.g. an unusual user name).</summary>
    private static void VoicePathTest()
    {
        string source = Path.Combine(Cliply.Core.Voice.SpeechModels.Directory, "model-en");
        string target = Path.Combine(_outDir, "Modell Jürg ł", "model-en");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string dest = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, true);
        }
        string native = Cliply.Core.Voice.SpeechModels.NativePath(target);
        Console.WriteLine($"   path       : {target}");
        Console.WriteLine($"   native path: {native}");
        Vosk.Vosk.SetLogLevel(-1);
        using (var model = new Vosk.Model(native))
        using (var rec = new Vosk.VoskRecognizer(model, 16000f, "[\"clip that\", \"[unk]\"]"))
            Console.WriteLine($"   load via NativePath: OK (word 'clip' known: {model.FindWord("clip") >= 0})");
        var direct = new Vosk.Model(target); // libvosk returns an empty handle instead of throwing
        bool loaded = typeof(Vosk.Model).GetField("handle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(direct) is System.Runtime.InteropServices.HandleRef h && h.Handle != IntPtr.Zero;
        Console.WriteLine($"   load with the unconverted path: {(loaded ? "OK" : "FAILED – this is what the 8.3 conversion prevents")}");
        if (loaded) direct.Dispose();
        try
        {
            // the guarded loader must report the problem instead of handing out an empty model
            var info = Cliply.Core.Voice.SpeechModels.Analyze(["clip that"]);
            Console.WriteLine($"   guarded loader: \"clip that\" supported={info[0].Info.Supported}");
        }
        catch (Exception ex) { Console.WriteLine($"   guarded loader threw: {ex.Message}"); }
    }

    // ------------------------------------------------------------------ screenshot (via Desktop Duplication)

    private static unsafe void Screenshot(string pngPath)
    {
        var monitor = DisplayEnumerator.FindMonitor(null)!;
        using var d3d = D3DContext.Create(D3DContext.FindAdapterForMonitor(monitor.Handle));
        var target = new CaptureTarget(CaptureTargetKind.Monitor, monitor.Handle, monitor.DisplayLabel, monitor.RefreshRate);
        using var dup = new DuplicationCaptureSource(d3d, target, true);
        for (int i = 0; i < 40 && dup.FramesArrived == 0; i++) { dup.Poll(); Thread.Sleep(25); }
        if (!dup.TryGetLatest(out var tex, out int w, out int h)) throw new InvalidOperationException("no frame");
        using var staging = d3d.Device.CreateTexture2D(new Vortice.Direct3D11.Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new Vortice.DXGI.SampleDescription(1, 0), Usage = Vortice.Direct3D11.ResourceUsage.Staging,
            CPUAccessFlags = Vortice.Direct3D11.CpuAccessFlags.Read,
        });
        var raw = new byte[w * h * 4];
        lock (d3d.Lock)
        {
            d3d.Context.CopyResource(staging, tex!);
            d3d.Context.Map(staging, 0, Vortice.Direct3D11.MapMode.Read, Vortice.Direct3D11.MapFlags.None, out Vortice.Direct3D11.MappedSubresource m).CheckError();
            for (int y = 0; y < h; y++) new ReadOnlySpan<byte>((byte*)m.DataPointer + (long)y * m.RowPitch, w * 4).CopyTo(raw.AsSpan(y * w * 4));
            d3d.Context.Unmap(staging, 0);
        }
        string rawPath = pngPath + ".raw";
        File.WriteAllBytes(rawPath, raw);
        Run("ffmpeg", $"-v error -y -f rawvideo -pix_fmt bgra -s {w}x{h} -i \"{rawPath}\" -vf scale=iw/2:-2 \"{pngPath}\"");
        File.Delete(rawPath);
        Console.WriteLine($"screenshot: {pngPath}");
    }

    // ------------------------------------------------------------------ border experiment

    private static void BorderTest()
    {
        var monitor = DisplayEnumerator.FindMonitor(null)!;
        using var d3d = D3DContext.Create(D3DContext.FindAdapterForMonitor(monitor.Handle));
        Console.WriteLine($"OS: {Environment.OSVersion.Version}");
        foreach (var t in new[] { "Windows.Graphics.Capture.GraphicsCaptureAccess" })
            Console.WriteLine($"type {t}: {Windows.Foundation.Metadata.ApiInformation.IsTypePresent(t)}");
        Console.WriteLine($"IsBorderRequired present: {Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired")}");
        // 1) set IsBorderRequired directly (without RequestAccessAsync)
        var target = new CaptureTarget(CaptureTargetKind.Monitor, monitor.Handle, monitor.DisplayLabel, monitor.RefreshRate);
        using (var cap = new WgcCaptureSource(d3d, target, true, 60)) { Thread.Sleep(1500); Console.WriteLine($"direct: frames={cap.FramesArrived}"); }
        // 2) request access on an STA thread
        var th = new Thread(() =>
        {
            try
            {
                var r = Windows.Graphics.Capture.GraphicsCaptureAccess.RequestAccessAsync(Windows.Graphics.Capture.GraphicsCaptureAccessKind.Borderless).AsTask().GetAwaiter().GetResult();
                Console.WriteLine($"STA RequestAccessAsync: {r}");
            }
            catch (Exception ex) { Console.WriteLine($"STA RequestAccessAsync failed: 0x{ex.HResult:X8} {ex.Message}"); }
        });
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        th.Join();
        try
        {
            var r = Windows.Graphics.Capture.GraphicsCaptureAccess.RequestAccessAsync(Windows.Graphics.Capture.GraphicsCaptureAccessKind.Borderless).AsTask().GetAwaiter().GetResult();
            Console.WriteLine($"MTA RequestAccessAsync: {r}");
        }
        catch (Exception ex) { Console.WriteLine($"MTA RequestAccessAsync failed: 0x{ex.HResult:X8} {ex.Message}"); }
    }

    // ------------------------------------------------------------------ live capture

    private static void LiveTest(int targetHeight)
    {
        var monitor = DisplayEnumerator.FindMonitor(null) ?? throw new InvalidOperationException("Kein Monitor gefunden");
        var adapter = D3DContext.FindAdapterForMonitor(monitor.Handle);
        Console.WriteLine($"== Live capture: {monitor.DisplayLabel} on {adapter}");
        using var d3d = D3DContext.Create(adapter);
        WgcCaptureSource.RequestBorderlessAccessAsync().GetAwaiter().GetResult();

        int fps = Math.Min(60, monitor.RefreshRate);
        var (w, h) = EncoderCatalog.OutputSize(monitor.Width, monitor.Height, targetHeight, VideoCodec.H264);
        long bitrate = EncoderCatalog.RecommendedBitrate(w, h, fps, VideoCodec.H264, QualityPreset.Balanced);

        VideoEncoder? enc = null;
        foreach (var def in EncoderCatalog.CandidateOrder(EncoderKind.Auto, d3d.Adapter.Vendor, true))
        {
            foreach (bool d3d11 in def.SupportsD3D11Input ? new[] { true, false } : new[] { false })
            {
                try { enc = VideoEncoder.Open(new VideoEncoderSettings(def, VideoCodec.H264, w, h, fps, bitrate, QualityPreset.Balanced, d3d11), d3d); break; }
                catch (Exception ex) { Console.WriteLine($"   {def.ShortName} ({(d3d11 ? "d3d11" : "sysmem")}) unavailable: {ex.Message.Split('\n')[0]}"); }
            }
            if (enc != null) break;
        }
        if (enc == null) throw new InvalidOperationException("Kein Encoder verfügbar");
        Console.WriteLine($"   using {enc.Settings}");

        using (enc)
        {
            var buffer = new ReplayBuffer();
            buffer.Reset([enc.Format]);
            buffer.SetRetention(TimeSpan.FromSeconds(10));
            var timeline = new Timeline();
            var target = new CaptureTarget(CaptureTargetKind.Monitor, monitor.Handle, monitor.DisplayLabel, monitor.RefreshRate);
            bool useWgc = Environment.GetEnvironmentVariable("CLIPLY_WGC") == "1";
            IFrameSource source = useWgc ? new WgcFrameSource(new WgcCaptureSource(d3d, target, true, fps)) : new DuplicationCaptureSource(d3d, target, Environment.GetEnvironmentVariable("CLIPLY_NOCURSOR") != "1");
            Func<long> captured = () => source is WgcFrameSource wf ? wf.Capture.FramesArrived : ((DuplicationCaptureSource)source).FramesArrived;
            Console.WriteLine($"   capture backend: {(useWgc ? "WGC" : "Desktop Duplication")}");
            using var _src = source;
            using var converter = new FrameConverter(d3d, w, h, fps);
            using var pipeline = new VideoPipeline(d3d, source, converter, enc, buffer, timeline, fps);
            var proc = Process.GetCurrentProcess();
            pipeline.Start();

            for (int i = 1; i <= 12; i++)
            {
                Thread.Sleep(1000);
                proc.Refresh();
                var st = buffer.GetStats();
                Console.WriteLine($"   t={i,2}s frames={pipeline.FramesEncoded} skipped={pipeline.FramesSkipped} captured={captured()} enc={pipeline.AverageEncodeMs:F2}ms [{pipeline.TimingInfo}] buffer={st.BufferedDurationUs / 1e6:F1}s {st.Bytes / 1024 / 1024.0:F1}MB alloc={st.AllocatedBytes / 1024 / 1024}MB ws={proc.WorkingSet64 / 1024 / 1024}MB");
            }

            string clip1 = SaveClip(buffer, timeline, 10, "live_10s.mp4");
            Thread.Sleep(3000);
            string clip2 = SaveClip(buffer, timeline, 5, "live_5s.mp4");
            Console.WriteLine($"   pipeline kept running: frames={pipeline.FramesEncoded}, fault={pipeline.Fault?.Message ?? "none"}");
            pipeline.Stop();
            Verify(clip1);
            Verify(clip2);
            ExtractFrame(clip1, 5.0, "live_10s_frame.png");
        }
    }

    private static string SaveClip(ReplayBuffer buffer, Timeline timeline, int seconds, string name)
    {
        long endUs = timeline.NowUs;
        var sw = Stopwatch.StartNew();
        Thread.Sleep(250);
        using var snap = buffer.CreateSnapshot(endUs, seconds * 1_000_000L) ?? throw new InvalidOperationException("no snapshot");
        string file = Path.Combine(_outDir, name);
        var res = ClipMuxer.Write(snap, file, ClipContainer.Mp4, new ClipMetadata("Live", "Desktop", DateTime.UtcNow));
        Console.WriteLine($"   saved {name}: {res.VideoFrames} frames, {res.Bytes / 1024} KB, span {snap.DurationSeconds:F2}s in {sw.ElapsedMilliseconds} ms");
        return file;
    }

    // ------------------------------------------------------------------ verification via ffprobe/ffmpeg CLI

    private static void Verify(string file)
    {
        string probe = Run("ffprobe", $"-v error -show_entries stream=codec_name,width,height,r_frame_rate,avg_frame_rate,nb_frames,duration,pix_fmt,color_space -show_entries format=duration,size -of compact \"{file}\"");
        Console.WriteLine("   ffprobe: " + probe.Replace("\r", "").Replace("\n", " | "));
        string decode = Run("ffmpeg", $"-v error -i \"{file}\" -f null -");
        Console.WriteLine(string.IsNullOrWhiteSpace(decode) ? "   decode: OK (no errors)" : "   decode errors: " + decode.Trim());
    }

    private static void ExtractFrame(string file, double at, string png)
    {
        string outFile = Path.Combine(_outDir, png);
        Run("ffmpeg", $"-v error -y -ss {at.ToString(System.Globalization.CultureInfo.InvariantCulture)} -i \"{file}\" -frames:v 1 -vf scale=960:-2 \"{outFile}\"");
        Console.WriteLine($"   frame extracted: {outFile}");
    }

    private static string Run(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.RedirectStandardInput = true;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return stdout.Result + stderr.Result;
    }
}
