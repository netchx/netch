using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public class HttpUtil : ServerUtilBase, IServerUtil
{
    public ushort Priority { get; } = 0;

    public string TypeName { get; } = "HTTP";

    public string FullName { get; } = "HTTP";

    public string ShortName { get; } = "HTTP";

    public string[] UriScheme { get; } = { "http", "https" };

    public Type ServerType { get; } = typeof(HttpServer);

    public string GetShareLink(Server s)
    {
        return string.Empty;
    }

    public IEnumerable<Server> ParseUri(string text) => ParseUri(text, subscription: false);

    internal static IEnumerable<Server> ParseUri(string text, bool subscription)
    {
        var url = Utils.Utils.TryUri(text);
        if (url == null || !ServerValidator.IsValidPort(url.Port) || string.IsNullOrEmpty(url.IdnHost))
            return [];

        // A landing page or a subscription URL is not a proxy, even when it uses HTTPS.
        var authority = text.AsSpan(text.IndexOf("://", StringComparison.Ordinal) + 3);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) authority = authority[..end];
        var colon = authority.LastIndexOf(':');
        var explicitPort = colon > Math.Max(authority.LastIndexOf(']'), authority.LastIndexOf('@'));
        if (url.AbsolutePath != "/" || explicitPort && colon == authority.Length - 1 ||
            subscription && !explicitPort && url.UserInfo.Length == 0)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidFormat, "http", "Expected an HTTP proxy endpoint, not a web URL.");

        // ParseQueryString drops bare parameters. Check the original keys too, so a web token
        // alongside a valid proxy option cannot make a landing page look like a server.
        if (url.Query.Length > 1)
        {
            foreach (var part in url.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = part.IndexOf('=');
                if (equals <= 0 || Utils.Utils.UrlDecode(part[..equals]).ToLowerInvariant() is not
                    ("headers" or "tls" or "security" or "sni" or "servername" or "fp" or "alpn" or "insecure"
                        or "allowinsecure" or "allow_insecure" or "skip-cert-verify" or "pcs" or "ech" or "echforcequery" or "ech_force_query"))
                    throw new SubscriptionParseException(SubscriptionIssueKind.InvalidFormat, "http", "Unexpected HTTP proxy URL parameters.");
            }
        }
        var query = Utils.Utils.ParseQueryString(url.Query);

        var server = new HttpServer(url.IdnHost, (ushort)url.Port)
        {
            Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped),
            StreamSecurity = url.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? Constants.StreamSecurity : Constants.None
        };
        if (url.UserInfo.IsNotEmpty())
        {
            var (user, pass, hasSeparator) = SplitUserInfo(url.UserInfo);
            if (!hasSeparator)
            {
                string credentials;
                try { credentials = ShareLink.URLSafeBase64Decode(user); }
                catch (FormatException) { credentials = string.Empty; }
                var separator = credentials.IndexOf(':');
                if (separator > 0 && !credentials.Contains('\uFFFD') && !credentials.Any(char.IsControl))
                {
                    user = credentials[..separator];
                    pass = credentials[(separator + 1)..];
                    hasSeparator = true;
                }
            }
            if (subscription && (!hasSeparator || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass)))
                throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, "http", "Incomplete HTTP proxy credentials.");
            server.Username = user;
            if (hasSeparator)
            {
                server.Password = pass;
            }
        }
        if (query.Count > 0)
        {
            var defaultSecurity = server.StreamSecurity;
            ResolveTlsQueryOnly(query, server);
            if (defaultSecurity == Constants.StreamSecurity && server.StreamSecurity == Constants.None)
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "tls", "An HTTPS proxy cannot disable TLS.");
            if (server.StreamSecurity.IsNullOrEmpty())
                server.StreamSecurity = defaultSecurity;
            var headers = GetQueryValue(query, "headers");
            if (headers.IsNotEmpty())
                server.ProtoExtra.HttpHeaders = headers;
        }
        return [server];
    }

    public bool CheckServer(Server s)
    {
        return s.Address.IsNotEmpty() && ServerValidator.IsValidPort(s.Port);
    }
}
