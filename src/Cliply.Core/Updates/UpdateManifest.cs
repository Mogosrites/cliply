using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cliply.Core.Updates;

/// <summary>
/// Description of a release ("latest.json"), signed with the Cliply release key (ECDSA P-256 / SHA-256).
/// Only a manifest with a valid signature is trusted and the setup must match its SHA-256 – so even a
/// compromised download location cannot deliver a forged update. Shared with tools/Cliply.ReleaseTool,
/// which creates and signs it, so both sides use exactly the same signed bytes.
/// </summary>
public sealed class UpdateManifest
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("notes")] public string Notes { get; set; } = "";
    [JsonPropertyName("signature")] public string Signature { get; set; } = "";

    /// <summary>The exact bytes that are signed (every field except the signature itself).</summary>
    public byte[] SignedPayload() =>
        Encoding.UTF8.GetBytes($"cliply-update-v1\n{Version}\n{Url}\n{Sha256.ToLowerInvariant()}\n{Size}\n{Notes}");

    public void Sign(ECDsa privateKey) =>
        Signature = Convert.ToBase64String(privateKey.SignData(SignedPayload(), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    public bool VerifySignature(string publicKeyPem)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKeyPem);
            return key.VerifyData(SignedPayload(), Convert.FromBase64String(Signature), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The version as major.minor.build (null if malformed).</summary>
    public Version? ParsedVersion =>
        System.Version.TryParse(Version, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // readable umlauts
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static UpdateManifest? Parse(string json) => JsonSerializer.Deserialize<UpdateManifest>(json, Options);
}
