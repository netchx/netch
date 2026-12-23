using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Utils;

namespace Netch.Servers;

public sealed class NaiveUtil : SingboxUtilBase, IServerUtil
{
    public ushort Priority { get; } = 7;
    public string TypeName { get; } = nameof(EConfigType.Naive);
    public string FullName { get; } = "NaiveProxy";
    public string ShortName { get; } = "Naive";
    public string[] UriScheme { get; } = ["naive", "naive+https", "naive+quic"];
    public Type ServerType { get; } = typeof(NaiveServer);

    // Older imports stored overrides that the Naive outbound never used.
    internal static void ClearLegacyTlsOverrides(Server server)
    {
        server.AllowInsecure = null;
        server.Alpn = string.Empty;
        server.Fingerprint = string.Empty;
    }

    public string GetShareLink(Server s)
    {
        var query = TlsQuery(s);
        var extra = s.ProtoExtra;
        query.AddNumber("insecure-concurrency", extra.InsecureConcurrency, minimum: 1);
        if (extra.NaiveQuic == true) query.Add("quic-congestion-control", extra.CongestionControl);
        if (extra.Uot == true) query.Add("uot", "1");
        var scheme = extra.NaiveQuic == true ? "naive+quic://" : "naive+https://";
        return s.Username.IsNotEmpty() ? query.BuildWithCredentials(scheme) : query.BuildWithToken(s.Password, scheme);
    }

    public IEnumerable<Server> ParseUri(string text)
    {
        var url = Utils.Utils.TryUri(text);
        if (url == null || url.IdnHost.IsNullOrEmpty()) return [];
        var (user, pass, hasSeparator) = SplitUserInfo(url.UserInfo);
        var server = new NaiveServer()
        {
            Address = url.IdnHost,
            Port = url.Port < 0 ? 443 : url.Port,
            Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped)
        };
        if (hasSeparator)
        {
            server.Username = user;
            server.Password = pass;
        }
        else
        {
            server.Password = user;
        }
        var query = Utils.Utils.ParseQueryString(url.Query, static key => Utils.Utils.NormalizeQueryKey(key) switch
        {
            "sni" or "servername" => "sni",
            "disablesni" => "disable-sni",
            "utls" => "utls",
            "cert" or "certificate" or "certificatepath" or "pinsha256" or "hpkp" or "certificatepublickeysha256" or
            "fingerprint" or "clientfingerprint" or "clientcertificate" or "clientcertificatepath" or
            "clientkey" or "clientkeypath" => "certificate",
            _ => null
        });
        if (QueryFlag(query, "disable-sni") == true || QueryFlag(query, "utls") == true ||
            query.GetValues("certificate")?.Any(value => value.Length > 0) == true)
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "tls",
                "NaiveProxy links cannot preserve this TLS option.");
        if (QueryOption(query, "sni", value => value, StringComparer.OrdinalIgnoreCase) is { } sni)
            query["sni"] = sni;
        if (url.Scheme.Contains("quic", StringComparison.OrdinalIgnoreCase) || ParseBoolFlag(GetQueryValue(query, "quic")) == true)
            server.ProtoExtra.NaiveQuic = true;
        ResolveTlsQueryOnly(query, server);
        if (server.StreamSecurity.IsNullOrEmpty())
            server.StreamSecurity = Constants.StreamSecurity;
        if (int.TryParse(GetFirstQueryValue(query, "insecure-concurrency", "insecure_concurrency"), out var concurrency) && concurrency > 0)
            server.ProtoExtra.InsecureConcurrency = concurrency;
        server.ProtoExtra.CongestionControl = GetFirstQueryValue(query, "quic-congestion-control", "quic_congestion_control", "congestion_control", "congestion-control");
        server.ProtoExtra.Uot = ParseUdpOverTcp(query);
        return [server];
    }

    public bool CheckServer(Server s) => s.Address.IsNotEmpty() && ServerValidator.IsValidPort(s.Port) && s.Password.IsNotEmpty();
}
