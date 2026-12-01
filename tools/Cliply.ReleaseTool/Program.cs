using System.Security.Cryptography;
using Cliply.Core.Updates;

// Release helper for the in-app update (not shipped):
//   genkey   <privateKey.pem> <UpdateKey.cs>      creates the signing key pair (once)
//   manifest <setup.exe> <version> <url> <privateKey.pem> <latest.json> [notes.txt]
return args.FirstOrDefault() switch
{
    "genkey" when args.Length == 3 => GenKey(args[1], args[2]),
    "manifest" when args.Length is 6 or 7 => Manifest(args[1], args[2], args[3], args[4], args[5], args.Length == 7 ? args[6] : null),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("usage: genkey <privateKey.pem> <UpdateKey.cs> | manifest <setup.exe> <version> <url> <privateKey.pem> <latest.json> [notes.txt]");
    return 2;
}

static int GenKey(string privatePath, string publicCs)
{
    if (File.Exists(privatePath))
    {
        Console.Error.WriteLine($"A signing key exists already ({privatePath}) – it is not overwritten: installed Cliply versions only accept updates signed with it.");
        return 1;
    }
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(privatePath))!);
    File.WriteAllText(privatePath, key.ExportPkcs8PrivateKeyPem());
    var lines = key.ExportSubjectPublicKeyInfoPem().Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
    File.WriteAllText(publicCs,
        "namespace Cliply.Core.Updates;\n\n" +
        "/// <summary>Public part of the release signing key (created by tools/Cliply.ReleaseTool genkey).\n" +
        "/// Cliply only installs updates signed with the matching private key, which never leaves the release PC.</summary>\n" +
        "public static class UpdateKey\n{\n" +
        "    public const string PublicKeyPem =\n" +
        string.Join(" +\n", lines.Select(l => $"        \"{l}\\n\"")) + ";\n}\n");
    Console.WriteLine($"private key: {privatePath} (keep it safe, never publish it)\npublic key:  {publicCs}");
    return 0;
}

static int Manifest(string setup, string version, string url, string keyPath, string outJson, string? notesFile)
{
    using var key = ECDsa.Create();
    key.ImportFromPem(File.ReadAllText(keyPath));
    using var fs = File.OpenRead(setup);
    var m = new UpdateManifest
    {
        Version = version,
        Url = url,
        Size = fs.Length,
        Sha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant(),
        Notes = notesFile != null && File.Exists(notesFile) ? File.ReadAllText(notesFile).Replace("\r", "").Trim() : "",
    };
    m.Sign(key);
#if HAS_UPDATE_KEY
    // The key must match the public key built into Cliply, otherwise no installation would accept this update.
    if (!m.VerifySignature(UpdateKey.PublicKeyPem))
    {
        Console.Error.WriteLine("The signing key does not match src/Cliply.Core/Updates/UpdateKey.cs – manifest not written.");
        return 1;
    }
#else
    Console.Error.WriteLine("src/Cliply.Core/Updates/UpdateKey.cs is missing – run genkey first.");
    return 1;
#endif
    File.WriteAllText(outJson, m.ToJson());
    Console.WriteLine($"manifest: {outJson} – {version}, {m.Size:N0} bytes, sha256 {m.Sha256[..16]}…");
    return 0;
}
