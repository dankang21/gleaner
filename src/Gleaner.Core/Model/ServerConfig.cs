using System.Text.Json.Serialization;
using Gleaner.Core.Common;

namespace Gleaner.Core.Model;

/// <summary>
/// One configured news server (account). Persisted in settings.json.
/// Groups are subscribed per server; downloads may use every enabled server
/// in <see cref="Priority"/> order (lower value first, higher values act as fill/backup servers).
/// </summary>
public sealed class ServerConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Display name; falls back to <see cref="Host"/> when empty.</summary>
    public string Name { get; set; } = "";

    public string Host { get; set; } = "";

    public int Port { get; set; } = 563;

    /// <summary>Implicit TLS (normally port 563 or 443).</summary>
    public bool UseSsl { get; set; } = true;

    /// <summary>Accept certificates that fail validation (self-signed etc.). Off by default.</summary>
    public bool AllowInvalidCertificate { get; set; }

    public string? Username { get; set; }

    /// <summary>Password protected with Windows DPAPI (see <see cref="SecretProtector"/>). Never store plain text here.</summary>
    public string? ProtectedPassword { get; set; }

    /// <summary>Maximum simultaneous connections to this server (downloads + browsing share them).</summary>
    public int Connections { get; set; } = 8;

    /// <summary>0 = primary. Servers with a higher value are only asked for articles missing on lower-value servers.</summary>
    public int Priority { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Socket read/connect timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Use RFC 8054 COMPRESS DEFLATE (whole session) when the server advertises it; plain session otherwise.</summary>
    public bool UseHeaderCompression { get; set; }

    /// <summary>Subscribed newsgroups on this server, in display order.</summary>
    public List<string> SubscribedGroups { get; set; } = new();

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Host : Name;

    [JsonIgnore]
    public bool HasCredentials => !string.IsNullOrEmpty(Username);

    /// <summary>Returns the plain-text password ("" when none).</summary>
    public string GetPassword() =>
        string.IsNullOrEmpty(ProtectedPassword) ? "" : SecretProtector.Unprotect(ProtectedPassword);

    /// <summary>Stores <paramref name="plain"/> DPAPI-protected (null/empty clears it).</summary>
    public void SetPassword(string? plain) =>
        ProtectedPassword = string.IsNullOrEmpty(plain) ? null : SecretProtector.Protect(plain);

    /// <summary>True when connection-relevant settings differ (pools must drop existing connections).</summary>
    public bool ConnectionSettingsDiffer(ServerConfig other) =>
        !string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase)
        || Port != other.Port
        || UseSsl != other.UseSsl
        || AllowInvalidCertificate != other.AllowInvalidCertificate
        || !string.Equals(Username ?? "", other.Username ?? "", StringComparison.Ordinal)
        || PasswordDiffers(other)
        || TimeoutSeconds != other.TimeoutSeconds
        || UseHeaderCompression != other.UseHeaderCompression;

    private bool PasswordDiffers(ServerConfig other)
    {
        if (string.Equals(ProtectedPassword ?? "", other.ProtectedPassword ?? "", StringComparison.Ordinal)) return false;
        // DPAPI output is randomized: the same password saved twice gives different blobs, so compare the plain text.
        // Blobs that cannot be decrypted (GetPassword returns "") count as different.
        string mine = GetPassword();
        return mine.Length == 0 || !string.Equals(mine, other.GetPassword(), StringComparison.Ordinal);
    }

    public ServerConfig Clone()
    {
        var c = (ServerConfig)MemberwiseClone();
        c.SubscribedGroups = new List<string>(SubscribedGroups);
        return c;
    }

    public override string ToString() => $"{DisplayName} ({Host}:{Port}{(UseSsl ? ", SSL" : "")})";
}
