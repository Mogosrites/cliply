using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Cliply.Core.Audio;
using Cliply.Core.Diagnostics;
using Cliply.Core.Settings;
using FFmpeg.AutoGen;
using Vosk;

namespace Cliply.Core.Voice;

/// <summary>A command that was heard. Deliberately contains no transcript of what else was said.</summary>
/// <param name="DelaySeconds">Time between the end of the spoken phrase and its detection.</param>
public sealed record VoiceMatch(string Phrase, double Confidence, string Language, double DelaySeconds);

public sealed record VoicePhraseInfo(string Phrase, bool Supported, string? Language, string? Problem)
{
    public string LanguageName => Language switch { "de" => "Deutsch", "en" => "Englisch", _ => "" };
}

/// <summary>
/// Offline speech models (Vosk, Apache-2.0) shipped in "voice-models\&lt;lang&gt;" next to the executable.
/// Models are loaded once per process and shared.
/// </summary>
public static class SpeechModels
{
    private static readonly Dictionary<string, Model> Loaded = new();
    private static readonly object Lock = new();
    private static bool _logConfigured;

    public static string Directory
    {
        get
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "voice-models");
            if (System.IO.Directory.Exists(dir)) return dir;
            // Development fallback (running from bin\ without the bundled models)
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                string candidate = Path.Combine(d.FullName, "third_party", "vosk-models");
                if (System.IO.Directory.Exists(candidate)) return candidate;
            }
            return dir;
        }
    }

    /// <summary>Languages in preference order (English first: "Clip that" is the classic command).</summary>
    public static IReadOnlyList<string> Languages =>
        new[] { "en", "de" }.Where(l => File.Exists(Path.Combine(Directory, "model-" + l, "am", "final.mdl"))).ToList();

    public static Model Get(string language)
    {
        lock (Lock)
        {
            if (Loaded.TryGetValue(language, out var model)) return model;
            if (!_logConfigured)
            {
                // One BLAS thread is plenty for a single audio stream and avoids reserving per-thread buffers.
                Environment.SetEnvironmentVariable("OPENBLAS_NUM_THREADS", "1");
                Environment.SetEnvironmentVariable("OMP_NUM_THREADS", "1");
                Vosk.Vosk.SetLogLevel(-1);
                _logConfigured = true;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string path = Path.Combine(Directory, "model-" + language);
            model = new Model(NativePath(path));
            // libvosk returns no model (instead of an error) when files cannot be read; using it would crash.
            if (typeof(Model).GetField("handle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    ?.GetValue(model) is HandleRef { Handle: 0 })
                throw new IOException($"Das Sprachmodell ({language}) konnte nicht geladen werden: {path}");
            Loaded[language] = model;
            Log.Info("Voice", $"Speech model '{language}' loaded in {sw.ElapsedMilliseconds} ms");
            return model;
        }
    }

    /// <summary>
    /// libvosk receives the model path as an ANSI string. Characters outside the system code page (e.g. in an
    /// unusual Windows user name, which is part of the install path) would break loading, so such paths are
    /// replaced by their 8.3 short form when one exists.
    /// </summary>
    public static string NativePath(string path)
    {
        if (path.All(c => c < 128)) return path;
        var buffer = new char[1024];
        uint n = GetShortPathName(path, buffer, (uint)buffer.Length);
        if (n > 0 && n < buffer.Length)
        {
            var shortPath = new string(buffer, 0, (int)n);
            if (shortPath.All(c => c < 128)) return shortPath;
        }
        return path;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string longPath, [Out] char[] shortPath, uint bufferLength);

    /// <summary>Frees models that are not in use (e.g. after voice commands were switched off).</summary>
    public static void ReleaseExcept(IEnumerable<string> keep)
    {
        lock (Lock)
        {
            var keepSet = new HashSet<string>(keep);
            foreach (var lang in Loaded.Keys.Where(k => !keepSet.Contains(k)).ToList())
            {
                Loaded[lang].Dispose();
                Loaded.Remove(lang);
                Log.Info("Voice", $"Speech model '{lang}' released");
            }
        }
    }

    /// <summary>Spelling-insensitive form for comparing words ("groß" = "gross", "für" = "fuer").</summary>
    public static string Fold(string word) =>
        word.Replace("ß", "ss").Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue");

    /// <summary>Lowercase, punctuation removed, single spaces.</summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text.ToLower(CultureInfo.GetCultureInfo("de-DE")))
            sb.Append(char.IsLetterOrDigit(c) || c == '\'' ? c : ' ');
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Spelling variants so that Swiss "Fussball" also finds the model word "fußball" etc.</summary>
    public static IEnumerable<string> Variants(string normalized, string language)
    {
        var set = new List<string> { normalized };
        if (language == "de")
        {
            set.Add(normalized.Replace("ss", "ß"));
            set.Add(normalized.Replace("ß", "ss"));
            set.Add(normalized.Replace("ae", "ä").Replace("oe", "ö").Replace("ue", "ü"));
            set.Add(normalized.Replace("ae", "ä").Replace("oe", "ö").Replace("ue", "ü").Replace("ss", "ß"));
        }
        return set.Distinct();
    }

    /// <summary>For every phrase: which model can recognize it (all words must be in its vocabulary).</summary>
    public static IReadOnlyList<(VoicePhraseInfo Info, string? Variant)> Analyze(IEnumerable<string> phrases)
    {
        var result = new List<(VoicePhraseInfo, string?)>();
        var languages = Languages;
        foreach (var phrase in phrases)
        {
            string norm = Normalize(phrase);
            if (norm.Length == 0) { result.Add((new VoicePhraseInfo(phrase, false, null, "Leerer Befehl"), null)); continue; }
            (string Lang, string Variant)? hit = null;
            string? missing = null, loadError = null;
            foreach (var lang in languages)
            {
                Model model;
                try { model = Get(lang); }
                catch (Exception ex)
                {
                    loadError ??= ex.Message;
                    Log.Error("Voice", $"Speech model '{lang}' could not be loaded", ex);
                    continue;
                }
                foreach (var variant in Variants(norm, lang))
                {
                    var unknown = variant.Split(' ').FirstOrDefault(w => model.FindWord(w) < 0);
                    if (unknown == null) { hit = (lang, variant); break; }
                    missing ??= unknown;
                }
                if (hit != null) break;
            }
            result.Add(hit is { } h
                ? (new VoicePhraseInfo(phrase, true, h.Lang, null), h.Variant)
                : (new VoicePhraseInfo(phrase, false, null, languages.Count == 0 ? "Keine Sprachmodelle installiert"
                    : missing == null && loadError != null ? loadError
                    : $"Das Wort „{missing}“ kennt die Spracherkennung nicht – bitte anders formulieren."), null));
        }
        return result;
    }
}

/// <summary>
/// Listens to a microphone and raises <see cref="Recognized"/> when one of the configured phrases is
/// spoken (e.g. "Clip that"). Recognition is grammar-restricted (phrases + filler words + [unk]) per language
/// model, which keeps CPU usage low and false triggers rare.
/// Privacy: audio is only processed in memory, packet by packet, and never stored or sent anywhere. No
/// transcript leaves this class – only which command was heard and how certain the recognizer was.
/// </summary>
public sealed unsafe class VoiceCommandListener : IDisposable
{
    private const int SampleRate = 16000;
    /// <summary>How often the running hypothesis is checked while someone keeps talking (200 ms of audio).</summary>
    private const int PartialCheckSamples = SampleRate / 5;
    /// <summary>A phrase at the end of the running hypothesis counts as complete once it is this old (300 ms).</summary>
    private const int SettleSamples = SampleRate * 3 / 10;

    private sealed class LanguageRecognizer
    {
        public required string Language { get; init; }
        public required VoskRecognizer Recognizer { get; init; }
        public required Dictionary<string, string> PhraseByVariant { get; init; }
        public int SamplesSinceCheck;
        public string? PendingVariant;
        public int PendingIndex;
        public long PendingSince;
    }

    private readonly List<LanguageRecognizer> _recognizers = [];
    private readonly VoiceSettings _settings;
    /// <summary>Minimum confidence for commands of two or more words / of a single word. A single word carries
    /// less evidence, so it needs a little more certainty (tested: "der Ball" was heard as "Fussball" with 75 %).</summary>
    private readonly double _threshold, _singleWordThreshold;
    private CaptureStream? _capture;
    private short[] _buffer = new short[SampleRate];
    private long _lastTriggerTicks;
    private long _streamSamples;
    private readonly object _lock = new();

    /// <summary>
    /// Decide while the speaker is still talking (default). Without it a phrase is only evaluated after a pause,
    /// which during constant game chatter can take many seconds. Switched off only for comparison tests.
    /// </summary>
    public bool EarlyDetection { get; set; } = true;

    /// <summary>A configured phrase was recognized (raised on the capture thread).</summary>
    public event Action<VoiceMatch>? Recognized;
    /// <summary>A command was heard but not accepted because the recognizer was not certain enough.</summary>
    public event Action<VoiceMatch>? Rejected;

    public IReadOnlyList<VoicePhraseInfo> Phrases { get; }
    public bool HasActivePhrases => _recognizers.Count > 0;
    public string? DeviceName => _capture?.DeviceName;
    public bool IsListening => _capture?.IsActive ?? false;
    public string? Error => _capture?.LastError;
    public float Level => _capture?.Peak ?? 0;

    public VoiceCommandListener(VoiceSettings settings)
    {
        _settings = settings;
        _threshold = settings.Sensitivity switch { VoiceSensitivity.Low => 0.9, VoiceSensitivity.High => 0.55, _ => 0.75 };
        _singleWordThreshold = Math.Min(0.97, _threshold + 0.05);
        var analysis = SpeechModels.Analyze(settings.Phrases);
        Phrases = analysis.Select(a => a.Info).ToList();

        foreach (var group in analysis.Where(a => a.Info.Supported).GroupBy(a => a.Info.Language!))
        {
            var map = new Dictionary<string, string>();
            foreach (var (info, variant) in group) map[variant!] = info.Phrase;
            var model = SpeechModels.Get(group.Key);
            // Grammar = phrases + frequent "filler" words as competitors + [unk]. Restricting the grammar keeps
            // CPU usage ~10x lower than free decoding; the fillers stop ordinary speech from being forced onto
            // a phrase (which a phrases-only grammar does, especially for single words).
            // A filler must not compete with a phrase word itself – neither another spelling ("groß"/"gross") nor
            // a part of it ("ball" in "fussball", tested: it splits the word) – otherwise the confidence is
            // shared between them and the command is no longer accepted.
            var phraseWords = map.Keys.SelectMany(k => k.Split(' ')).Select(SpeechModels.Fold).Distinct().ToList();
            var fillers = FillerWords.For(group.Key).Select(SpeechModels.Normalize)
                .Where(w => w.Length > 0 && model.FindWord(w) >= 0)
                .Where(w =>
                {
                    string f = SpeechModels.Fold(w);
                    return !phraseWords.Any(p => p == f || (f.Length >= 3 && p.Contains(f)));
                });
            // Every grammar entry has the same prior, so a multi-word phrase (one entry) beats any sequence of
            // separate words. That keeps commands reliable in noise, but also swallows sound-alikes – "click that"
            // becomes "clip that". Decoy entries with the sound-alike in place of the command word compete fairly.
            var decoys = map.Keys.SelectMany(k => FillerWords.Decoys(k, group.Key))
                .Where(d => !map.ContainsKey(d) && d.Split(' ').All(w => model.FindWord(w) >= 0));
            var grammar = JsonSerializer.Serialize(map.Keys.Concat(decoys).Concat(fillers).Append("[unk]").Distinct().ToArray());
            var rec = new VoskRecognizer(model, SampleRate, grammar);
            rec.SetWords(true);
            _recognizers.Add(new LanguageRecognizer { Language = group.Key, Recognizer = rec, PhraseByVariant = map });
            Log.Info("Voice", $"Listening for {string.Join(", ", map.Values.Select(v => $"\"{v}\""))} ({group.Key})");
        }
        foreach (var p in Phrases.Where(p => !p.Supported)) Log.Warn("Voice", $"Phrase \"{p.Phrase}\" ignored: {p.Problem}");
    }

    public void Start(string? deviceId)
    {
        if (_recognizers.Count == 0 || _capture != null) return;
        _capture = new CaptureStream("Sprachbefehl", deviceId, loopback: false, SampleRate, 1, AVSampleFormat.AV_SAMPLE_FMT_S16, OnAudio);
        _capture.Start();
    }

    private void OnAudio(byte* data, int frames)
    {
        if (_buffer.Length < frames) _buffer = new short[frames];
        new ReadOnlySpan<short>(data, frames).CopyTo(_buffer);
        Process(_buffer, frames);
    }

    /// <summary>Feeds 16 kHz mono PCM directly (self-test); call <see cref="Flush"/> at the end.</summary>
    public void Feed(short[] samples, int count) => Process(samples, count);

    public void Flush()
    {
        lock (_lock)
            foreach (var r in _recognizers) Evaluate(r, r.Recognizer.FinalResult());
    }

    private void Process(short[] samples, int count)
    {
        lock (_lock)
        {
            _streamSamples += count;
            foreach (var r in _recognizers)
            {
                if (r.Recognizer.AcceptWaveform(samples, count))
                {
                    ResetPending(r);
                    Evaluate(r, r.Recognizer.Result());
                }
                else if (EarlyDetection && (r.SamplesSinceCheck += count) >= PartialCheckSamples)
                {
                    r.SamplesSinceCheck = 0;
                    if (PhraseCompleteInPartial(r))
                    {
                        ResetPending(r);
                        Evaluate(r, r.Recognizer.FinalResult()); // ends the utterance now; confidence check as usual
                    }
                }
            }
        }
    }

    private static void ResetPending(LanguageRecognizer r)
    {
        r.PendingVariant = null;
        r.SamplesSinceCheck = 0;
    }

    /// <summary>
    /// Vosk only finalizes an utterance after a pause. When the running hypothesis already contains a complete
    /// phrase – more speech follows it, or it stayed unchanged at the end for 300 ms – the utterance is finalized
    /// right away, so "Clip that" works without having to stop talking afterwards.
    /// </summary>
    private bool PhraseCompleteInPartial(LanguageRecognizer r)
    {
        string[] tokens;
        try
        {
            using var doc = JsonDocument.Parse(r.Recognizer.PartialResult());
            tokens = (doc.RootElement.TryGetProperty("partial", out var p) ? p.GetString() ?? "" : "")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (JsonException) { return false; }

        foreach (var variant in r.PhraseByVariant.Keys)
        {
            var words = variant.Split(' ');
            int i = IndexOf(tokens, words);
            if (i < 0) continue;
            if (i + words.Length < tokens.Length) return true;                 // more speech follows the phrase
            if (r.PendingVariant == variant && r.PendingIndex == i)
                return _streamSamples - r.PendingSince >= SettleSamples;      // unchanged at the end long enough
            r.PendingVariant = variant;
            r.PendingIndex = i;
            r.PendingSince = _streamSamples;
            return false;
        }
        r.PendingVariant = null;
        return false;
    }

    private static int IndexOf(string[] tokens, string[] phrase)
    {
        for (int i = 0; i + phrase.Length <= tokens.Length; i++)
        {
            int k = 0;
            while (k < phrase.Length && tokens[i + k] == phrase[k]) k++;
            if (k == phrase.Length) return i;
        }
        return -1;
    }

    /// <summary>Called with the recognizer lock held.</summary>
    private void Evaluate(LanguageRecognizer r, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var words) || words.GetArrayLength() == 0) return;
            var list = words.EnumerateArray().Select(w => (
                Word: w.GetProperty("word").GetString() ?? "",
                Conf: w.GetProperty("conf").GetDouble(),
                End: w.TryGetProperty("end", out var e) ? e.GetDouble() : 0)).ToList();
            var tokens = list.Select(w => w.Word).ToArray();
            double position = _streamSamples / (double)SampleRate; // word times are positions in the same audio stream

            VoiceMatch? best = null;
            double bestThreshold = _threshold;
            foreach (var (variant, phrase) in r.PhraseByVariant)
            {
                var pw = variant.Split(' ');
                for (int i = 0; i + pw.Length <= tokens.Length; i++)
                {
                    if (!pw.Select((w, k) => tokens[i + k] == w).All(x => x)) continue;
                    double conf = list.Skip(i).Take(pw.Length).Min(w => w.Conf);
                    if (best != null && conf <= best.Confidence) continue;
                    best = new VoiceMatch(phrase, conf, r.Language, Math.Max(0, position - list[i + pw.Length - 1].End));
                    bestThreshold = pw.Length == 1 ? _singleWordThreshold : _threshold;
                }
            }
            if (best == null) return;
            if (best.Confidence < bestThreshold)
            {
                Log.Info("Voice", $"Ignored \"{best.Phrase}\" (confidence {best.Confidence:P0} below {bestThreshold:P0})");
                Rejected?.Invoke(best);
                return;
            }
            long now = Environment.TickCount64;
            if (now - _lastTriggerTicks < _settings.CooldownSeconds * 1000L) return;
            _lastTriggerTicks = now;
            Log.Info("Voice", $"Recognized \"{best.Phrase}\" ({best.Confidence:P0}, {best.DelaySeconds:F1} s after the phrase)");
            Recognized?.Invoke(best);
        }
        catch (Exception ex) { Log.Debug("Voice", $"Result parsing failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        _capture?.Dispose();
        _capture = null;
        lock (_lock)
        {
            foreach (var r in _recognizers) r.Recognizer.Dispose();
            _recognizers.Clear();
        }
    }
}
