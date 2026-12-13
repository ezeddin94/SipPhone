namespace SipPhone.Core;

public enum SipTransportKind { Udp, Tcp }

/// <summary>Account and network settings for the diagnostic stack.</summary>
public sealed record DiagSettings
{
    /// <summary>Registrar / proxy as host[:port]. Empty means peer-to-peer mode.</summary>
    public string Server { get; init; } = "";

    /// <summary>SIP user (extension), e.g. "100".</summary>
    public string Username { get; init; } = "";

    /// <summary>Optional authentication user if it differs from <see cref="Username"/>.</summary>
    public string AuthUsername { get; init; } = "";

    public string Password { get; init; } = "";

    /// <summary>Local SIP port. Not 5060 by default so a softphone on the same PC can keep it.</summary>
    public int LocalPort { get; init; } = 5070;

    public SipTransportKind Transport { get; init; } = SipTransportKind.Udp;

    /// <summary>Requested registration lifetime in seconds.</summary>
    public int RegisterExpiry { get; init; } = 300;

    public bool HasServer => !string.IsNullOrWhiteSpace(Server);

    public string EffectiveAuthUser => string.IsNullOrWhiteSpace(AuthUsername) ? Username : AuthUsername;

    /// <summary>Server host without port, used as SIP domain.</summary>
    public string ServerHost
    {
        get
        {
            var s = Server.Trim();
            if (s.StartsWith('[')) return s[..(s.IndexOf(']') + 1)];          // [IPv6]:port
            var colon = s.LastIndexOf(':');
            return colon > 0 && s.IndexOf(':') == colon ? s[..colon] : s;
        }
    }
}
