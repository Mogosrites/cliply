using System.IO.Pipes;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Cliply.StreamDeck;

/// <summary>
/// Elgato Stream Deck plugin for Cliply. Started by the Stream Deck app with
/// -port &lt;n&gt; -pluginUUID &lt;id&gt; -registerEvent &lt;event&gt; -info &lt;json&gt;.
/// Talks to the running Cliply through its control pipe and shows the state on the keys.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        string? port = Arg("-port"), uuid = Arg("-pluginUUID"), registerEvent = Arg("-registerEvent");
        if (port == null || uuid == null || registerEvent == null)
        {
            PluginLog.Write("Missing Stream Deck launch arguments – this program is started by the Stream Deck app.");
            return 1;
        }

        using var ws = new ClientWebSocket();
        try
        {
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None);
            var plugin = new CliplyPlugin(ws);
            await plugin.SendAsync(new JsonObject { ["event"] = registerEvent, ["uuid"] = uuid });
            PluginLog.Write($"Registered with Stream Deck on port {port}");
            await plugin.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            PluginLog.Write("Fatal: " + ex);
            return 2;
        }
    }
}

/// <summary>Handles Stream Deck events and keeps the key states in sync with Cliply.</summary>
internal sealed class CliplyPlugin(ClientWebSocket ws)
{
    private const string Prefix = "com.cliply.streamdeck.";
    private readonly Dictionary<string, string> _contexts = new();     // context -> action
    private readonly Dictionary<string, string> _shown = new();        // context -> last sent state/title (avoid flooding)
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private JsonNode? _status;
    private bool _online;

    public async Task RunAsync()
    {
        using var cts = new CancellationTokenSource();
        var poll = Task.Run(() => PollLoopAsync(cts.Token));
        var buffer = new byte[16 * 1024];
        var message = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                string json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                try { await HandleAsync(JsonNode.Parse(json)); }
                catch (Exception ex) { PluginLog.Write($"Event failed: {ex.Message}"); }
            }
        }
        finally { cts.Cancel(); }
        try { await poll; } catch { }
    }

    private async Task HandleAsync(JsonNode? e)
    {
        if (e == null) return;
        string evt = e["event"]?.GetValue<string>() ?? "";
        string context = e["context"]?.GetValue<string>() ?? "";
        string action = (e["action"]?.GetValue<string>() ?? "").Replace(Prefix, "");
        switch (evt)
        {
            case "willAppear":
                lock (_contexts) _contexts[context] = action;
                _shown.Remove(context);
                await RefreshStatusAsync();
                break;
            case "willDisappear":
                lock (_contexts) _contexts.Remove(context);
                _shown.Remove(context);
                break;
            case "keyDown":
                await OnKeyDownAsync(context, action);
                break;
        }
    }

    private async Task OnKeyDownAsync(string context, string action)
    {
        string command = action switch
        {
            "save" => "save",
            "pause" => "toggle-pause",
            "length" => "cycle-length",
            "voice" => "toggle-voice",
            "record" => "toggle-recording",
            _ => "",
        };
        if (command.Length == 0) return;
        string? reply = await CliplyPipe.SendAsync(command, command == "save" ? 20000 : 5000);
        bool ok = reply != null && reply.StartsWith("ok", StringComparison.Ordinal);
        PluginLog.Write($"{action}: {reply ?? "Cliply not running"}");
        if (action == "save" || !ok)
            await SendAsync(new JsonObject { ["event"] = ok ? "showOk" : "showAlert", ["context"] = context });
        await RefreshStatusAsync();
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool any;
                lock (_contexts) any = _contexts.Count > 0;
                if (any) await RefreshStatusAsync();
            }
            catch (Exception ex) { PluginLog.Write($"Poll failed: {ex.Message}"); }
            try { await Task.Delay(1500, ct); } catch { }
        }
    }

    private async Task RefreshStatusAsync()
    {
        string? reply = await CliplyPipe.SendAsync("status", 2000);
        _online = reply != null && reply.StartsWith('{');
        _status = _online ? JsonNode.Parse(reply!) : null;
        List<KeyValuePair<string, string>> contexts;
        lock (_contexts) contexts = _contexts.ToList();
        foreach (var (context, action) in contexts) await UpdateKeyAsync(context, action);
    }

    private async Task UpdateKeyAsync(string context, string action)
    {
        string state = _status?["state"]?.GetValue<string>() ?? "Stopped";
        bool recording = _online && state is "Recording" or "Paused";
        bool voice = _online && (_status?["voice"]?.GetValue<bool>() ?? false);
        int clipLength = _status?["clipLength"]?.GetValue<int>() ?? 0;

        int keyState = action switch
        {
            "save" => recording ? 0 : 1,
            "pause" => state == "Paused" ? 1 : 0,
            "voice" => voice ? 0 : 1,
            "record" => recording ? 0 : 1,
            _ => 0,
        };
        string? title = action switch
        {
            "length" => _online && clipLength > 0 ? $"{clipLength} s" : "–",
            _ when !_online => "Cliply aus",
            _ => null,
        };

        string key = $"{keyState}|{title}";
        if (_shown.TryGetValue(context, out var last) && last == key) return;
        _shown[context] = key;
        if (action != "length")
            await SendAsync(new JsonObject { ["event"] = "setState", ["context"] = context, ["payload"] = new JsonObject { ["state"] = keyState } });
        // Without "title" the Stream Deck app restores the user's/default title.
        var payload = new JsonObject { ["target"] = 0 };
        if (title != null) payload["title"] = title;
        await SendAsync(new JsonObject { ["event"] = "setTitle", ["context"] = context, ["payload"] = payload });
    }

    public async Task SendAsync(JsonObject message)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await _sendLock.WaitAsync();
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _sendLock.Release(); }
    }
}

/// <summary>Client for Cliply's local control pipe (one request line → one response line).</summary>
internal static class CliplyPipe
{
    public static async Task<string?> SendAsync(string command, int timeoutMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var pipe = new NamedPipeClientStream(".", $"Cliply.Control.{Environment.UserName}", PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(Math.Min(1000, timeoutMs), cts.Token);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(command.AsMemory(), cts.Token);
            return await reader.ReadLineAsync(cts.Token);
        }
        catch { return null; }
    }
}

internal static class PluginLog
{
    private static readonly string File = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cliply", "logs", "streamdeck-plugin.log");
    private static readonly object Lock = new();

    public static void Write(string message)
    {
        try
        {
            lock (Lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File)!);
                var info = new FileInfo(File);
                if (info.Exists && info.Length > 512 * 1024) info.Delete();
                System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
