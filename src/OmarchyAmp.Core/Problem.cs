using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace OmarchyAmp.Core;

/// <summary>What sort of thing went wrong, for the picture and the advice in the error dialog.</summary>
public enum ProblemKind
{
    Other,
    /// <summary>The network, a proxy or the server isn't there, or doesn't answer.</summary>
    Network,
    /// <summary>A secure (SSL/TLS) connection couldn't be set up.</summary>
    Secure,
    /// <summary>Something answered, and said no.</summary>
    Refused,
}

/// <summary>
/// Something that failed, in words for the user: what, why, what to do about it, and the technical
/// details to pass on. .NET's own message for a failed secure connection is only "see inner
/// exception", so <see cref="From"/> looks through the whole chain for the cause.
/// </summary>
public sealed record Problem(ProblemKind Kind, string Title, string Reason, string? Advice, string Details)
{
    /// <summary>The Radio Browser search that failed, when trying it again without SSL could help.</summary>
    public bool CanSearchWithoutSsl { get; init; }

    public static Problem From(string title, Exception ex)
    {
        var (kind, reason, advice) = Explain(ex);
        return new Problem(kind, title, reason, advice, DetailsOf(ex));
    }

    /// <summary>One plain sentence or two on why it failed, for a status line.</summary>
    public static string ReasonFor(Exception ex) => Explain(ex).Reason;

    private static IEnumerable<Exception> Chain(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException) yield return e;
    }

    private static (ProblemKind Kind, string Reason, string? Advice) Explain(Exception ex)
    {
        var chain = Chain(ex).ToList();
        var http = chain.OfType<HttpRequestException>().ToList();
        var auth = chain.OfType<AuthenticationException>().LastOrDefault();
        if (auth is not null || http.Any(h => h.HttpRequestError == HttpRequestError.SecureConnectionError))
        {
            return auth?.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase) == true
                ? (ProblemKind.Secure, "This computer doesn't trust the certificate it was shown, so no secure (SSL) connection was made.",
                    "Work networks often put their own certificate in place of the site's to inspect traffic. If yours does, IT can say whether this site is allowed. A wrong date or time on this computer causes it too.")
                : (ProblemKind.Secure, "The secure (SSL) connection was cut off before it was set up.",
                    "Networks that filter secure traffic do this, and so do some proxies and security programs. On a work network, IT can say whether this site is allowed.");
        }
        if (http.Any(h => h.HttpRequestError == HttpRequestError.ProxyTunnelError))
            return (ProblemKind.Refused, "The network's proxy wouldn't let the connection through.", "On a work network, IT can say whether this site is allowed.");
        if (http.Select(h => h.StatusCode).FirstOrDefault(c => c is not null) is { } status && http[0].Message is var said)
        {
            // The app's own messages (a refused sign-in) say more than the number does.
            var own = said.StartsWith("Response status code", StringComparison.Ordinal) ? $"The server said no: {(int)status} {Words(status)}." : ex.Message;
            return status == HttpStatusCode.ProxyAuthenticationRequired
                ? (ProblemKind.Refused, "The network's proxy wants a sign-in first (407).", "Check the proxy settings of this computer.")
                : (ProblemKind.Refused, own, (int)status >= 500 ? "The server is having trouble. Try again later." : null);
        }
        var socket = chain.OfType<SocketException>().LastOrDefault();
        if (http.Any(h => h.HttpRequestError == HttpRequestError.NameResolutionError) || socket?.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData)
            return (ProblemKind.Network, "The address couldn't be found.", "Check the internet connection. Some networks also hide the addresses of sites they block.");
        if (socket?.SocketErrorCode == SocketError.ConnectionRefused)
            return (ProblemKind.Network, "Nothing is answering at that address (the connection was refused).", "The server may be off, or a firewall may be in the way.");
        if (http.Any(h => h.HttpRequestError == HttpRequestError.ConnectionError))
            return (ProblemKind.Network, "The server couldn't be reached.", "Check the internet connection. The server may be off, or a firewall may be in the way.");
        // Anything else already says what's wrong: this app's own messages, a decoder's, yt-dlp's.
        return (http.Count > 0 ? ProblemKind.Network : ProblemKind.Other, ex.Message, null);
    }

    private static string Words(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Forbidden => "Forbidden",
        HttpStatusCode.NotFound => "Not Found",
        HttpStatusCode.UnavailableForLegalReasons => "Unavailable For Legal Reasons",
        _ => string.Concat(status.ToString().Select((c, i) => i > 0 && char.IsUpper(c) ? " " + c : c.ToString())),
    };

    private static string DetailsOf(Exception ex)
    {
        var text = new StringBuilder();
        foreach (var e in Chain(ex))
        {
            if (text.Length > 0) text.Append('\n');
            text.Append(e.GetType().Name);
            if (e is HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } h) text.Append(" (").Append(h.HttpRequestError).Append(')');
            if (e is SocketException s) text.Append(" (").Append(s.SocketErrorCode).Append(')');
            text.Append(": ").Append(e.Message.Trim());
        }
        return text.ToString();
    }
}
