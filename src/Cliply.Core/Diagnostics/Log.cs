using System.Collections.Concurrent;
using System.Text;

namespace Cliply.Core.Diagnostics;

public enum LogLevel { Debug = 0, Info = 1, Warning = 2, Error = 3 }

public readonly record struct LogEntry(DateTime Time, LogLevel Level, string Source, string Message)
{
    public override string ToString()
        => $"{Time:yyyy-MM-dd HH:mm:ss.fff} [{Level.ToString().ToUpperInvariant()[..4]}] {Source}: {Message}";
}

/// <summary>
/// Thread-safe, non-blocking logger. Entries are written by a background thread to
/// %LOCALAPPDATA%\Cliply\logs\cliply-yyyyMMdd.log and kept in memory for the diagnostics view.
/// </summary>
public static class Log
{
    private const int MemoryCapacity = 600;
    private static readonly BlockingCollection<LogEntry> Queue = new(new ConcurrentQueue<LogEntry>(), 20000);
    private static readonly LinkedList<LogEntry> Recent = new();
    private static readonly object RecentLock = new();
    private static Thread? _writer;
    private static string? _directory;
    private static volatile bool _console;

    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;
    public static string? Directory => _directory;
    public static string? CurrentFile { get; private set; }

    /// <summary>Raised on the logging thread for every entry (used by the UI diagnostics page).</summary>
    public static event Action<LogEntry>? EntryWritten;

    public static void Initialize(string directory, bool echoToConsole = false)
    {
        if (_writer != null) return;
        _directory = directory;
        _console = echoToConsole;
        try { System.IO.Directory.CreateDirectory(directory); } catch { /* logging must never crash the app */ }
        CleanupOldLogs(directory, TimeSpan.FromDays(7));
        _writer = new Thread(WriterLoop) { IsBackground = true, Name = "Cliply.Log", Priority = ThreadPriority.BelowNormal };
        _writer.Start();
    }

    public static void Debug(string source, string message) => Write(LogLevel.Debug, source, message);
    public static void Info(string source, string message) => Write(LogLevel.Info, source, message);
    public static void Warn(string source, string message) => Write(LogLevel.Warning, source, message);
    public static void Error(string source, string message, Exception? ex = null)
        => Write(LogLevel.Error, source, ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");

    public static void Write(LogLevel level, string source, string message)
    {
        if (level < MinimumLevel) return;
        var entry = new LogEntry(DateTime.Now, level, source, message);
        lock (RecentLock)
        {
            Recent.AddLast(entry);
            if (Recent.Count > MemoryCapacity) Recent.RemoveFirst();
        }
        if (_console)
        {
            try { Console.WriteLine(entry.ToString()); } catch { }
        }
        Queue.TryAdd(entry);
    }

    public static IReadOnlyList<LogEntry> GetRecent()
    {
        lock (RecentLock) return Recent.ToList();
    }

    /// <summary>Blocks until queued entries are written (used before process exit).</summary>
    public static void Flush(int timeoutMs = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Queue.Count > 0 && sw.ElapsedMilliseconds < timeoutMs) Thread.Sleep(10);
        Thread.Sleep(30);
    }

    private static void WriterLoop()
    {
        StreamWriter? writer = null;
        string? openedFile = null;
        foreach (var entry in Queue.GetConsumingEnumerable())
        {
            try
            {
                if (_directory != null)
                {
                    var file = Path.Combine(_directory, $"cliply-{entry.Time:yyyyMMdd}.log");
                    if (file != openedFile)
                    {
                        writer?.Dispose();
                        writer = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false));
                        openedFile = file;
                        CurrentFile = file;
                    }
                    writer!.WriteLine(entry.ToString());
                    if (Queue.Count == 0 || entry.Level >= LogLevel.Warning) writer.Flush();
                }
                EntryWritten?.Invoke(entry);
            }
            catch
            {
                // Never let logging failures propagate.
            }
        }
    }

    private static void CleanupOldLogs(string directory, TimeSpan maxAge)
    {
        try
        {
            foreach (var f in System.IO.Directory.EnumerateFiles(directory, "cliply-*.log"))
            {
                if (DateTime.Now - File.GetLastWriteTime(f) > maxAge) File.Delete(f);
            }
        }
        catch { }
    }
}
