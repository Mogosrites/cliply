using System.IO.Pipes;
using System.Text;
using Cliply.Core.Diagnostics;
using Microsoft.Win32;

namespace Cliply.Core.Platform;

/// <summary>Windows autostart via HKCU\...\Run (no admin rights needed).</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Cliply";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch { return false; }
    }

    public static void Set(bool enabled, string executablePath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (enabled) key.SetValue(ValueName, $"\"{executablePath}\" --background");
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
            Log.Info("Autostart", enabled ? "enabled" : "disabled");
        }
        catch (Exception ex) { Log.Error("Autostart", "Could not change autostart", ex); }
    }
}

/// <summary>
/// Local control channel (named pipe, current user only). One request line → one response line.
/// Used for single-instance forwarding, the command line (Cliply.exe --save-clip) and
/// future integrations such as an Elgato Stream Deck plugin.
/// Commands: save [seconds] | pause | resume | toggle-pause | start | stop | toggle-recording |
///           length &lt;seconds&gt; | cycle-length | status | show | quit
/// </summary>
public sealed class CommandServer : IDisposable
{
    public static string PipeName => $"Cliply.Control.{Environment.UserName}";

    private readonly Func<string, Task<string>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public CommandServer(Func<string, Task<string>> handler)
    {
        _handler = handler;
        _loop = Task.Run(ListenAsync);
    }

    private async Task ListenAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                var client = pipe;
                pipe = null;
                _ = Task.Run(() => HandleAsync(client));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Warn("Command", $"Pipe error: {ex.Message}");
                await Task.Delay(500).ConfigureAwait(false);
            }
            finally { pipe?.Dispose(); }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                var readTask = reader.ReadLineAsync();
                if (await Task.WhenAny(readTask, Task.Delay(3000)).ConfigureAwait(false) != readTask) return;
                string? line = readTask.Result;
                if (string.IsNullOrWhiteSpace(line)) return;
                Log.Info("Command", $"Received: {line}");
                string response;
                try { response = await _handler(line.Trim()).ConfigureAwait(false); }
                catch (Exception ex) { response = "error " + ex.Message; }
                await writer.WriteLineAsync(response).ConfigureAwait(false);
            }
            catch (Exception ex) { Log.Debug("Command", $"Client error: {ex.Message}"); }
        }
    }

    /// <summary>Sends a command to the running instance. Returns null if none is running.</summary>
    public static string? Send(string command, int timeoutMs = 3000)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(timeoutMs);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            writer.WriteLine(command);
            var t = reader.ReadLineAsync();
            return t.Wait(timeoutMs + 5000) ? t.Result : null;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop.Wait(1000); } catch { }
    }
}

/// <summary>Ensures only one Cliply instance runs per user session.</summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    public bool IsFirst { get; }

    public SingleInstance(string name = "Local\\Cliply.SingleInstance")
    {
        _mutex = new Mutex(true, name, out bool created);
        IsFirst = created;
    }

    public void Dispose()
    {
        if (IsFirst) { try { _mutex.ReleaseMutex(); } catch { } }
        _mutex.Dispose();
    }
}
