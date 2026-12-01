using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Cliply.Core.Diagnostics;

namespace Cliply.Core.Updates;

public enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, Installing, Error }

/// <summary>
/// In-app updates from the Cliply releases on GitHub.
/// Privacy: the only thing sent is a plain HTTPS request for "latest.json" (and for the setup when you install) –
/// no ID, no settings, nothing about you or your recordings.
/// Security: the manifest must carry a valid signature of the release key, the version must be newer and the
/// downloaded setup must match the signed size and SHA-256 – otherwise nothing is installed.
/// </summary>
public sealed class UpdateService
{
    public const string ManifestUrl = "https://github.com/Mogosrites/cliply/releases/latest/download/latest.json";
    public const string ReleasesPage = "https://github.com/Mogosrites/cliply/releases/latest";

    private static readonly HttpClient Http = CreateClient();
    private readonly string _manifestUrl;
    private readonly string _publicKeyPem;
    private readonly string _downloadFolder;
    private readonly SemaphoreSlim _busy = new(1, 1);

    /// <param name="manifestUrl">, <paramref name="publicKeyPem"/>, <paramref name="downloadFolder"/>: only for tests.</param>
    public UpdateService(Version current, string? manifestUrl = null, string? publicKeyPem = null, string? downloadFolder = null)
    {
        Current = new Version(current.Major, current.Minor, Math.Max(0, current.Build));
        _manifestUrl = manifestUrl ?? ManifestUrl;
        _publicKeyPem = publicKeyPem ?? UpdateKey.PublicKeyPem;
        _downloadFolder = downloadFolder ?? DownloadFolder;
    }

    public Version Current { get; }
    public UpdateState State { get; private set; } = UpdateState.Idle;
    public UpdateManifest? Available { get; private set; }
    /// <summary>Download progress 0..1.</summary>
    public double Progress { get; private set; }
    public string? Error { get; private set; }
    public DateTime? LastCheck { get; private set; }
    public bool IsBusy => State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing;

    /// <summary>Raised on a worker thread whenever state or progress changes.</summary>
    public event Action? Changed;

    public static string DownloadFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cliply", "updates");

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true, // GitHub redirects release downloads to its file servers
            MaxAutomaticRedirections = 10,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Cliply-Updater"); // deliberately without version or system details
        return http;
    }

    /// <summary>Asks for the newest version. Returns the manifest if a newer, correctly signed version exists.</summary>
    public async Task<UpdateManifest?> CheckAsync(CancellationToken ct = default)
    {
        if (!await _busy.WaitAsync(0, ct)) return Available;
        try
        {
            Set(UpdateState.Checking);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            string json;
            using (var response = await Http.GetAsync(_manifestUrl, cts.Token).ConfigureAwait(false))
            {
                if (response.StatusCode == HttpStatusCode.NotFound) throw new UpdateException("Es ist noch keine Version veröffentlicht.");
                response.EnsureSuccessStatusCode();
                json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
            var m = UpdateManifest.Parse(json) ?? throw new UpdateException("Die Update-Information ist leer.");
            if (!m.VerifySignature(_publicKeyPem))
                throw new UpdateException("Die Update-Information ist nicht korrekt signiert und wird ignoriert.");
            var version = m.ParsedVersion ?? throw new UpdateException("Die Update-Information enthält keine gültige Version.");
            if (!IsAllowedUrl(m.Url) || m.Size <= 0 || m.Sha256.Length != 64)
                throw new UpdateException("Die Update-Information ist unvollständig.");
            LastCheck = DateTime.Now;
            if (version > Current)
            {
                Available = m;
                Log.Info("Update", $"Version {m.Version} is available (installed: {Current})");
                Set(UpdateState.Available);
                return m;
            }
            Available = null;
            Set(UpdateState.UpToDate);
            return null;
        }
        catch (Exception ex)
        {
            Fail(Describe(ex), ex);
            return null;
        }
        finally { _busy.Release(); }
    }

    /// <summary>Downloads the setup of <paramref name="m"/> and verifies size and SHA-256.</summary>
    public async Task<string> DownloadAsync(UpdateManifest m, CancellationToken ct = default)
    {
        await _busy.WaitAsync(ct).ConfigureAwait(false);
        string target = Path.Combine(_downloadFolder, $"Cliply-Setup-{m.ParsedVersion}.exe");
        string part = target + ".part";
        try
        {
            Progress = 0;
            Set(UpdateState.Downloading);
            Directory.CreateDirectory(_downloadFolder);
            using (var response = await Http.GetAsync(m.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 16];
                long total = 0;
                int read, lastPercent = -1;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > m.Size) throw new UpdateException("Die heruntergeladene Datei ist grösser als angekündigt.");
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    Progress = (double)total / m.Size;
                    int percent = (int)(Progress * 100);
                    if (percent != lastPercent) { lastPercent = percent; Changed?.Invoke(); }
                }
                if (total != m.Size) throw new UpdateException("Der Download ist unvollständig.");
                string hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                if (hash != m.Sha256.ToLowerInvariant())
                    throw new UpdateException("Die heruntergeladene Datei stimmt nicht mit der signierten Version überein – sie wird nicht installiert.");
            }
            File.Move(part, target, overwrite: true);
            Log.Info("Update", $"Downloaded and verified {Path.GetFileName(target)}");
            Set(UpdateState.Available);
            return target;
        }
        catch (Exception ex)
        {
            try { File.Delete(part); } catch { }
            Fail(Describe(ex), ex);
            throw new UpdateException(Error!);
        }
        finally { _busy.Release(); }
    }

    /// <summary>
    /// Starts the downloaded setup in update mode. It closes Cliply, installs the new version and starts it – and
    /// restores the previous version if Windows blocks the new one (e.g. Smart App Control).
    /// </summary>
    public void StartInstaller(string setupPath)
    {
        Set(UpdateState.Installing);
        try
        {
            Process.Start(new ProcessStartInfo(setupPath, "/S /update") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(setupPath)! });
            Log.Info("Update", $"Started {Path.GetFileName(setupPath)} in update mode");
        }
        catch (Exception ex)
        {
            Fail(ex is System.ComponentModel.Win32Exception
                ? "Windows hat das Update-Programm blockiert (z. B. Smart App Control). Cliply bleibt auf der bisherigen Version."
                : ex.Message, ex);
            throw new UpdateException(Error!);
        }
    }

    /// <summary>Removes downloaded setups (after a successful update).</summary>
    public static void CleanupDownloads()
    {
        try
        {
            if (!Directory.Exists(DownloadFolder)) return;
            foreach (var f in Directory.EnumerateFiles(DownloadFolder)) { try { File.Delete(f); } catch { } }
        }
        catch { }
    }

    /// <summary>HTTPS only – plain HTTP solely for a test server on this PC (the signature is checked either way).</summary>
    private static bool IsAllowedUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    private static string Describe(Exception ex) => ex switch
    {
        UpdateException u => u.Message,
        OperationCanceledException => "Der Update-Server antwortet nicht.",
        HttpRequestException => "Keine Verbindung zum Update-Server.",
        IOException io => "Datei-Fehler beim Update: " + io.Message,
        _ => ex.Message,
    };

    private void Set(UpdateState state)
    {
        State = state;
        if (state != UpdateState.Error) Error = null;
        Changed?.Invoke();
    }

    private void Fail(string message, Exception ex)
    {
        Error = message;
        State = UpdateState.Error;
        Log.Warn("Update", $"{message} ({ex.GetType().Name}: {ex.Message})");
        Changed?.Invoke();
    }
}

public sealed class UpdateException(string message) : Exception(message);
