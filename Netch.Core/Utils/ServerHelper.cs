using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Servers;

namespace Netch.Utils;

public static class ServerHelper
{
    internal static string GetRealityFingerprint(Server server)
    {
        var fingerprint = server.Fingerprint;
        if (string.IsNullOrWhiteSpace(fingerprint) || fingerprint.Equals(Constants.None, StringComparison.OrdinalIgnoreCase))
            fingerprint = Global.Settings.V2RayConfig.CoreBasicItem.DefFingerprint;
        return string.IsNullOrWhiteSpace(fingerprint) || fingerprint.Equals(Constants.None, StringComparison.OrdinalIgnoreCase)
            ? "chrome"
            : fingerprint;
    }

    static ServerHelper()
    {
        IServerUtil[] protocols =
        [
            new HttpUtil(), new SocksUtil(), new ShadowsocksUtil(), new ShadowsocksRUtil(),
            new VLESSUtil(), new Hysteria2Util(), new TrojanUtil(), new VMessUtil(), new WireGuardUtil(),
            new TUICUtil(), new AnyTLSUtil(), new NaiveUtil(), new MASQUEUtil(), new ShadowTLSUtil(),
            new SSHUtil(), new TrustTunnelUtil(), new MieruUtil(), new ShadowQUICUtil(),
            new AmneziaWGUtil(), new ExternalCliUtil()
        ];
        ServerUtilDictionary = protocols.ToDictionary(util => util.TypeName);
    }

    public static Dictionary<string, IServerUtil> ServerUtilDictionary { get; }

    public static string GetDisplayName(EConfigType type) => GetDisplayName(GetUtilByTypeName(type.ToString()));

    public static string GetDisplayName(IServerUtil util) => util.TypeName switch
    {
        nameof(EConfigType.SOCKS) => "SOCKS5",
        nameof(EConfigType.HTTP) => "HTTP / HTTPS",
        nameof(EConfigType.ShadowsocksR) => "ShadowsocksR (SSR)",
        nameof(EConfigType.ExternalCli) => i18N.Translate("External CLI"),
        _ => util.FullName
    };

    public static IServerUtil GetUtilByTypeName(string typeName)
    {
        if (ServerUtilDictionary.TryGetValue(typeName, out var exact))
            return exact;

        return ServerUtilDictionary.Values.FirstOrDefault(util =>
                   util.TypeName.Equals(typeName, StringComparison.OrdinalIgnoreCase))
               ?? throw new NotSupportedException("Specified server type is not supported.");
    }

    public static IServerUtil? GetUtilByUriScheme(string scheme)
    {
        return ServerUtilDictionary.Values.SingleOrDefault(i => i.UriScheme.Any(s => s.Equals(scheme, StringComparison.OrdinalIgnoreCase)));
    }

    public static Type GetTypeByTypeName(string typeName)
    {
        return GetUtilByTypeName(typeName).ServerType;
    }
}
