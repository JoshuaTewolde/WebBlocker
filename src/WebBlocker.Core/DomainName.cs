using System.Text.RegularExpressions;

namespace WebBlocker.Core;

/// <summary>Turns whatever the user typed ("https://www.Reddit.com/r/x") into a bare domain ("reddit.com").</summary>
public static partial class DomainName
{
    [GeneratedRegex("^(?!-)[a-z0-9-]{1,63}(?<!-)$")]
    private static partial Regex LabelRegex();

    public static bool IsValidLabel(string label) => LabelRegex().IsMatch(label);

    public static string Normalize(string input)
    {
        var s = (input ?? "").Trim().ToLowerInvariant();
        if (s.StartsWith("*.")) s = s[2..];
        if (s.Length == 0) throw new ArgumentException("Site is empty.");
        if (!s.Contains("://")) s = "http://" + s;

        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.HostNameType != UriHostNameType.Dns)
            throw new ArgumentException($"'{input}' is not a website domain.");

        var host = uri.IdnHost.TrimEnd('.');       // IdnHost = punycode for non-ASCII names
        if (host.StartsWith("www.")) host = host[4..];

        var labels = host.Split('.');
        if (labels.Length < 2 || !labels.All(IsValidLabel))
            throw new ArgumentException($"'{input}' is not a website domain.");
        return host;
    }

    public static bool IsSameOrSubdomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The host from what a browser's address bar shows ("reddit.com/r/x", "https://a.b/c").
    /// Null for searches being typed, internal pages (chrome://, about:) and files.
    /// </summary>
    public static string? HostFromAddressBar(string? value)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s) || s.Any(char.IsWhiteSpace)) return null;

        var colon = s.IndexOf(':');
        var slashes = s.IndexOf("://", StringComparison.Ordinal);
        if (colon >= 0 && colon != slashes)
        {
            // "about:blank", "chrome:...": a scheme without "//". Also "host:port/x", which we allow.
            var afterColon = s[(colon + 1)..];
            if (!(afterColon.Length > 0 && char.IsAsciiDigit(afterColon[0]))) return null;
        }
        if (slashes >= 0)
        {
            var scheme = s[..slashes].ToLowerInvariant();
            if (scheme is not ("http" or "https")) return null;
        }
        else s = "http://" + s;

        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.HostNameType != UriHostNameType.Dns) return null;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host.Contains('.') ? host : null;
    }

    public static string NormalizeSubdomain(string input)
    {
        var s = (input ?? "").Trim().ToLowerInvariant().TrimEnd('.');
        var labels = s.Split('.');
        if (s.Length == 0 || !labels.All(IsValidLabel))
            throw new ArgumentException($"'{input}' is not a valid subdomain.");
        return s;
    }
}
