using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cliply.Core.Diagnostics;
using Cliply.Core.Interop;
using Cliply.Core.Media;
using Cliply.Core.Settings;

namespace Cliply.Core.Clips;

public sealed record ClipEntry(
    string Path, string Title, string Game, DateTime Created, long SizeBytes,
    double DurationSeconds, int Width, int Height, double Fps, string Codec, int AudioTracks)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Resolution => Height > 0 ? $"{Width}×{Height}" : "–";
    public string ShortQuality => Height > 0 ? $"{Height}p{Math.Round(Fps)}" : "";
}

/// <summary>
/// The clips folder as a library: scans files, caches metadata (so thousands of clips load
/// instantly), creates thumbnails in the background and watches the folder for changes.
/// </summary>
public sealed class ClipLibrary : IDisposable
{
    private static readonly string[] Extensions = [".mp4", ".mkv"];
    private readonly Func<string> _folder;
    private readonly string _cacheFile = Path.Combine(SettingsStore.LocalDataDirectory, "library-cache.json");
    private readonly string _thumbDir = Path.Combine(SettingsStore.LocalDataDirectory, "thumbnails");
    private readonly object _lock = new();
    private Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private List<ClipEntry> _clips = [];
    private FileSystemWatcher? _watcher;
    private string? _watchedFolder;
    private readonly Timer _debounce;
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly ConcurrentDictionary<string, Task<string?>> _thumbTasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _thumbLimiter = new(2, 2);
    private bool _cacheDirty;

    private sealed record CacheEntry(long Size, long Ticks, double Duration, int Width, int Height, double Fps, string Codec, int Audio, string? Game, DateTime? Created);

    /// <summary>Raised (on a worker thread) after the clip list changed.</summary>
    public event Action? Changed;

    public ClipLibrary(Func<string> folderProvider)
    {
        _folder = folderProvider;
        _debounce = new Timer(_ => _ = RefreshAsync(), null, Timeout.Infinite, Timeout.Infinite);
        LoadCache();
    }

    public string Folder => _folder();

    public IReadOnlyList<ClipEntry> Clips { get { lock (_lock) return _clips; } }

    public long TotalBytes { get { lock (_lock) return _clips.Sum(c => c.SizeBytes); } }

    public async Task RefreshAsync()
    {
        await _scanLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string folder = _folder();
            EnsureWatcher(folder);
            var result = await Task.Run(() => Scan(folder)).ConfigureAwait(false);
            lock (_lock) _clips = result;
            SaveCache();
        }
        catch (Exception ex) { Log.Error("Library", "Scanning the clips folder failed", ex); }
        finally { _scanLock.Release(); }
        Changed?.Invoke();
    }

    private List<ClipEntry> Scan(string folder)
    {
        var list = new List<ClipEntry>();
        if (!Directory.Exists(folder)) return list;
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            if (!Extensions.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;
            var entry = Load(file);
            if (entry != null) list.Add(entry);
        }
        return list.OrderByDescending(c => c.Created).ToList();
    }

    private ClipEntry? Load(string file)
    {
        try
        {
            var fi = new FileInfo(file);
            if (!fi.Exists || fi.Length == 0) return null;
            CacheEntry? ce;
            lock (_lock) _cache.TryGetValue(file, out ce);
            if (ce == null || ce.Size != fi.Length || ce.Ticks != fi.LastWriteTimeUtc.Ticks)
            {
                if (IsLocked(file)) return null; // still being written by another program
                var info = MediaProbe.Probe(file);
                string? game = null;
                if (info?.Comment is { } comment && comment.StartsWith("Cliply|game=", StringComparison.Ordinal)) game = comment[12..];
                ce = new CacheEntry(fi.Length, fi.LastWriteTimeUtc.Ticks, info?.DurationSeconds ?? 0, info?.Width ?? 0, info?.Height ?? 0,
                    info?.Fps ?? 0, info?.VideoCodec ?? "", info?.AudioTracks ?? 0, game, info?.CreationTimeUtc);
                lock (_lock) { _cache[file] = ce; _cacheDirty = true; }
            }
            string title = Path.GetFileNameWithoutExtension(file);
            string game2 = ce.Game ?? ClipNaming.GameFromFileName(title) ?? "Sonstige";
            DateTime created = ce.Created?.ToLocalTime() ?? fi.CreationTime;
            return new ClipEntry(file, title, game2, created, fi.Length, ce.Duration, ce.Width, ce.Height, ce.Fps, ce.Codec, ce.Audio);
        }
        catch (Exception ex)
        {
            Log.Debug("Library", $"{Path.GetFileName(file)}: {ex.Message}");
            return null;
        }
    }

    private static bool IsLocked(string file)
    {
        try { using var _ = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); return false; }
        catch (IOException) { return true; }
    }

    /// <summary>Adds a just-saved clip immediately (no need to wait for the watcher).</summary>
    public async Task<ClipEntry?> AddAsync(string path)
    {
        var entry = await Task.Run(() => Load(path)).ConfigureAwait(false);
        if (entry == null) return null;
        lock (_lock)
        {
            _clips = _clips.Where(c => !c.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).Append(entry)
                .OrderByDescending(c => c.Created).ToList();
        }
        SaveCache();
        _ = GetThumbnailAsync(entry);
        Changed?.Invoke();
        return entry;
    }

    // ------------------------------------------------------------------ thumbnails

    public string ThumbnailPathFor(ClipEntry clip)
    {
        string key = $"{clip.Path.ToLowerInvariant()}|{clip.SizeBytes}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..20];
        return Path.Combine(_thumbDir, hash + ".jpg");
    }

    /// <summary>Returns the thumbnail path, generating it in the background if needed (null on failure).</summary>
    public Task<string?> GetThumbnailAsync(ClipEntry clip)
    {
        string thumb = ThumbnailPathFor(clip);
        if (File.Exists(thumb)) return Task.FromResult<string?>(thumb);
        return _thumbTasks.GetOrAdd(thumb, _ => Task.Run(async () =>
        {
            await _thumbLimiter.WaitAsync().ConfigureAwait(false);
            try { return MediaProbe.CreateThumbnail(clip.Path, thumb) ? thumb : null; }
            finally { _thumbLimiter.Release(); _thumbTasks.TryRemove(thumb, out Task<string?>? _); }
        }));
    }

    // ------------------------------------------------------------------ file operations

    /// <summary>Deletes a clip – to the recycle bin by default.</summary>
    public bool Delete(ClipEntry clip, bool permanently = false)
    {
        try
        {
            bool ok;
            if (permanently) { File.Delete(clip.Path); ok = true; }
            else ok = Native.MoveToRecycleBin(clip.Path);
            if (!ok) return false;
            TryDelete(ThumbnailPathFor(clip));
            lock (_lock)
            {
                _clips = _clips.Where(c => c.Path != clip.Path).ToList();
                _cache.Remove(clip.Path);
                _cacheDirty = true;
            }
            Log.Info("Library", $"Deleted {clip.FileName}{(permanently ? " (permanently)" : " (recycle bin)")}");
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Library", $"Deleting {clip.FileName} failed", ex);
            return false;
        }
    }

    /// <summary>Renames a clip (keeps the extension). Returns the new entry or throws with a user-facing message.</summary>
    public ClipEntry Rename(ClipEntry clip, string newTitle)
    {
        string name = ClipNaming.SanitizeName(newTitle);
        string target = Path.Combine(Path.GetDirectoryName(clip.Path)!, name + Path.GetExtension(clip.Path));
        if (string.Equals(target, clip.Path, StringComparison.OrdinalIgnoreCase) && name == clip.Title) return clip;
        if (File.Exists(target) && !string.Equals(target, clip.Path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Es gibt bereits einen Clip mit diesem Namen.");
        string oldThumb = ThumbnailPathFor(clip);
        File.Move(clip.Path, target);
        var renamed = clip with { Path = target, Title = name };
        try { if (File.Exists(oldThumb)) File.Move(oldThumb, ThumbnailPathFor(renamed), overwrite: true); } catch { }
        lock (_lock)
        {
            if (_cache.Remove(clip.Path, out var ce)) _cache[target] = ce with { Ticks = new FileInfo(target).LastWriteTimeUtc.Ticks };
            _clips = _clips.Select(c => c.Path == clip.Path ? renamed : c).ToList();
            _cacheDirty = true;
        }
        SaveCache();
        Log.Info("Library", $"Renamed {clip.FileName} → {Path.GetFileName(target)}");
        Changed?.Invoke();
        return renamed;
    }

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    // ------------------------------------------------------------------ watcher & cache

    private void EnsureWatcher(string folder)
    {
        if (_watchedFolder == folder && _watcher != null) return;
        _watcher?.Dispose();
        _watcher = null;
        _watchedFolder = folder;
        try
        {
            Directory.CreateDirectory(folder);
            _watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = false, EnableRaisingEvents = false };
            _watcher.Created += OnFsEvent;
            _watcher.Deleted += OnFsEvent;
            _watcher.Renamed += OnFsEvent;
            _watcher.Changed += OnFsEvent;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Log.Warn("Library", $"Folder watcher unavailable: {ex.Message}"); }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        string ext = Path.GetExtension(e.FullPath).ToLowerInvariant();
        string oldExt = e is RenamedEventArgs r ? Path.GetExtension(r.OldFullPath).ToLowerInvariant() : ext;
        if (!Extensions.Contains(ext) && !Extensions.Contains(oldExt)) return;
        _debounce.Change(800, Timeout.Infinite);
    }

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(_cacheFile)) return;
            var data = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(File.ReadAllText(_cacheFile));
            if (data != null) _cache = new Dictionary<string, CacheEntry>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) { Log.Debug("Library", $"Cache ignored: {ex.Message}"); }
    }

    private void SaveCache()
    {
        try
        {
            Dictionary<string, CacheEntry> copy;
            lock (_lock)
            {
                if (!_cacheDirty) return;
                var live = new HashSet<string>(_clips.Select(c => c.Path), StringComparer.OrdinalIgnoreCase);
                copy = _cache.Where(kv => live.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
                _cacheDirty = false;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            File.WriteAllText(_cacheFile + ".tmp", JsonSerializer.Serialize(copy));
            File.Move(_cacheFile + ".tmp", _cacheFile, overwrite: true);
        }
        catch (Exception ex) { Log.Debug("Library", $"Cache not saved: {ex.Message}"); }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _debounce.Dispose();
        SaveCache();
    }
}

/// <summary>Enforces the storage limit and age-based cleanup (only when enabled by the user).</summary>
public static class StorageManager
{
    /// <summary>Deletes the oldest clips permanently until the folder fits the limit. Returns deleted files.</summary>
    public static IReadOnlyList<string> Enforce(ClipLibrary library, StorageSettings settings, string? keepPath = null)
    {
        var deleted = new List<string>();
        if (!settings.AutoDeleteEnabled) return deleted;
        var clips = library.Clips.OrderBy(c => c.Created).ToList();
        long limit = (long)(settings.MaxStorageGb * 1024 * 1024 * 1024);
        long total = clips.Sum(c => c.SizeBytes);
        var cutoff = settings.AutoDeleteDays > 0 ? DateTime.Now.AddDays(-settings.AutoDeleteDays) : DateTime.MinValue;
        foreach (var clip in clips)
        {
            if (string.Equals(clip.Path, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
            bool tooOld = clip.Created < cutoff;
            if (total <= limit && !tooOld) continue;
            if (library.Delete(clip, permanently: true))
            {
                total -= clip.SizeBytes;
                deleted.Add(clip.Path);
            }
        }
        if (deleted.Count > 0) Log.Info("Storage", $"Automatic cleanup removed {deleted.Count} clip(s).");
        return deleted;
    }

    public static (ulong Free, ulong Total) DriveSpace(string folder)
    {
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(folder)) ?? folder;
            return Native.GetDiskFreeSpaceExW(root, out ulong free, out ulong total, out _) ? (free, total) : (0, 0);
        }
        catch { return (0, 0); }
    }
}
