using System.Net;
using System.Text.RegularExpressions;

namespace BuildingOS.Shared.Infrastructure.Gateway;

/// <summary>
/// Reads the gateway id the mTLS-terminating ingress verified out of its trusted header. The header name
/// selects the format:
/// <list type="bullet">
/// <item><see cref="TraefikCertInfoHeader"/>: what Traefik's own <c>passTLSClientCert</c> middleware sends
/// (<c>info.subject.commonName</c> only). The gateway id is the CN of the client certificate, so no plugin
/// is needed to turn it into <c>X-Gateway-Id</c>.</item>
/// <item>any other name: the value is the gateway id itself (e.g. nginx / Envoy setting <c>X-Gateway-Id</c>).</item>
/// </list>
/// </summary>
public static partial class TrustedGatewayIdentity
{
    /// <summary>Header set by Traefik's <c>passTLSClientCert.info</c>.</summary>
    public const string TraefikCertInfoHeader = "X-Forwarded-Tls-Client-Cert-Info";

    /// <summary>
    /// The verified gateway id, or null when absent. Fails closed: more than one distinct value (an ingress
    /// that appends instead of overwriting, or a client smuggling its own header) or a certificate info value
    /// in an unexpected shape also yields null rather than a guess.
    /// </summary>
    /// <param name="values">Every value received for the header.</param>
    /// <param name="headerName">The configured trusted header.</param>
    public static string? Resolve(IEnumerable<string?> values, string headerName)
    {
        var isCertInfo = string.Equals(headerName, TraefikCertInfoHeader, StringComparison.OrdinalIgnoreCase);
        string? found = null;
        foreach (var raw in values)
        {
            var value = raw?.Trim();
            if (string.IsNullOrEmpty(value)) continue;
            if (isCertInfo)
            {
                value = CommonNameOfClientCertificate(value);
                if (value is null) return null;
            }
            if (found is not null && !string.Equals(found, value, StringComparison.Ordinal)) return null;
            found = value;
        }
        return found;
    }

    /// <summary>
    /// URL-encoded <c>Subject="CN=GW001"</c>; a client that sends its chain adds one <c>,Subject="CN=…"</c> per
    /// intermediate. Only the first entry is the client's own certificate. The whole value must have this shape,
    /// so a leaf without a CN (an empty first entry) is never confused with the CA that issued it.
    ///
    /// Traefik escapes the whole value, so an unescaped comma means that the server folded several headers into
    /// one value (as gRPC does): the ambiguous case, which must not be read as a certificate chain.
    /// </summary>
    private static string? CommonNameOfClientCertificate(string value)
    {
        if (value.Contains(',')) return null;
        var match = CertInfo().Match(WebUtility.UrlDecode(value));
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex("^Subject=\"CN=([^\",;]+)\"(?:,(?:Subject=\"CN=[^\"]*\")?)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CertInfo();
}
