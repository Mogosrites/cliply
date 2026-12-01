namespace Cliply.Core.Updates;

/// <summary>Public part of the release signing key (created by tools/Cliply.ReleaseTool genkey).
/// Cliply only installs updates signed with the matching private key, which never leaves the release PC.</summary>
public static class UpdateKey
{
    public const string PublicKeyPem =
        "-----BEGIN PUBLIC KEY-----\n" +
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEeuc+1yOYsi8d04patvwmGcBZEeVh\n" +
        "G9gyCiC71qqPSXS6pEt9OdIHb4N6OFNg+g0H4SR78FKvZgP/uahpH80wSQ==\n" +
        "-----END PUBLIC KEY-----\n";
}
