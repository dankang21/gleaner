namespace Gleaner.Core.Nntp;

/// <summary>Base class for NNTP failures. <see cref="Code"/> is the 3-digit response code (0 when not a server response).</summary>
public class NntpException : Exception
{
    public NntpException(string message, int code = 0, Exception? inner = null) : base(message, inner) => Code = code;
    public int Code { get; }
}

/// <summary>
/// Article does not exist / expired on this server (430, 423, 420, and 411 or 451, which some servers send for removed or
/// unavailable articles, e.g. "451 Article removed (DMCA)"). The connection stays usable. Try the next (fill) server.
/// </summary>
public sealed class NntpArticleNotFoundException : NntpException
{
    public NntpArticleNotFoundException(string message, int code) : base(message, code) { }
}

/// <summary>411 no such newsgroup.</summary>
public sealed class NntpNoSuchGroupException : NntpException
{
    public NntpNoSuchGroupException(string message, int code = 411) : base(message, code) { }
}

/// <summary>
/// Authentication rejected (481/482/502 after AUTHINFO) or required but no credentials configured (480).
/// A reply whose text reports a connection limit ("502 Too many connections") is
/// <see cref="NntpServiceUnavailableException"/> instead: the credentials are fine.
/// </summary>
public sealed class NntpAuthenticationException : NntpException
{
    public NntpAuthenticationException(string message, int code) : base(message, code) { }
}

/// <summary>
/// Server refuses service: greeting 400/502, "too many connections" (at the greeting, in reply to the login or to any
/// later command), 400 during session. Back off before retrying.
/// </summary>
public sealed class NntpServiceUnavailableException : NntpException
{
    public NntpServiceUnavailableException(string message, int code) : base(message, code) { }
}

/// <summary>Socket/TLS/timeout failure. The connection is unusable; reconnect.</summary>
public sealed class NntpConnectionException : NntpException
{
    public NntpConnectionException(string message, Exception? inner = null) : base(message, 0, inner) { }
}

/// <summary>Unexpected or malformed response. The connection state is unknown; reconnect.</summary>
public sealed class NntpProtocolException : NntpException
{
    public NntpProtocolException(string message, int code = 0) : base(message, code) { }
}
