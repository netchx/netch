using DnsClient;
using MaxMind.GeoIP2;
using Microsoft.Win32.TaskScheduler;
using Netch.Models;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Task = System.Threading.Tasks.Task;

namespace Netch.Utils;

public static class Utils
{
    private static readonly string _tag = "Utils";

    /// <summary>
    ///     The GeoIP database is memory mapped once and shared. Opening a new
    ///     reader for every lookup re-read the database and leaked the mapping.
    /// </summary>
    private static readonly Lazy<DatabaseReader?> GeoIpReader = new(() =>
    {
        try
        {
            return new DatabaseReader("bin\\GeoLite2-Country.mmdb");
        }
        catch (Exception e)
        {
            Log.Warning(e, "Load GeoIP database failed");
            return null;
        }
    });

    public static void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = path,
                UseShellExecute = true
            });
        }
        catch (Exception e)
        {
            Log.Warning(e, "Open \"{Uri}\" failed", path);
        }
    }

    public static async Task<int> TCPingAsync(IPAddress ip, int port, int timeout = 3000, CancellationToken ct = default)
    {
        if (port is <= 0 or > ushort.MaxValue)
            return DelayStatus.Unreachable;

        using var client = new TcpClient(ip.AddressFamily);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Math.Max(100, timeout));
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await client.ConnectAsync(ip, port, timeoutCts.Token);
            stopwatch.Stop();
            return Convert.ToInt32(stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return DelayStatus.Timeout;
        }
        catch (SocketException ex)
        {
            stopwatch.Stop();
            return ex.SocketErrorCode == SocketError.TimedOut ? DelayStatus.Timeout : DelayStatus.Unreachable;
        }
    }

    public static async Task<int> ICMPingAsync(IPAddress ip, int timeout = 3000, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(ip, TimeSpan.FromMilliseconds(Math.Max(100, timeout)), cancellationToken: ct);

            return reply.Status switch
            {
                IPStatus.Success => Convert.ToInt32(reply.RoundtripTime),
                IPStatus.TimedOut => DelayStatus.Timeout,
                _ => DelayStatus.Unreachable
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return DelayStatus.Timeout;
        }
        catch (PingException)
        {
            return DelayStatus.Unreachable;
        }
    }

    public static async Task<string> GetCityCodeAsync(string address)
    {
        var separator = address.IndexOf(':');
        if (IPEndPoint.TryParse(address, out var endpoint))
            address = endpoint.Address.ToString();
        else if (separator >= 0 && !IPAddress.TryParse(address, out _))
            address = address[..separator];

        string? country = null;
        try
        {
            var databaseReader = GeoIpReader.Value;
            if (databaseReader == null)
                return "Unknown";

            if (IPAddress.TryParse(address, out _))
            {
                country = databaseReader.Country(address).Country.IsoCode;
            }
            else
            {
                var dnsResult = await DnsUtils.LookupAsync(address);

                if (dnsResult != null)
                    country = databaseReader.Country(dnsResult).Country.IsoCode;
            }
        }
        catch
        {
            // ignored
        }

        country ??= "Unknown";

        return country;
    }

    public static async Task<string> Sha256CheckSumAsync(string filePath)
    {
        if (!File.Exists(filePath))
            return "";

        try
        {
            await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
            return await Sha256ComputeCoreAsync(fileStream);
        }
        catch (Exception e)
        {
            Log.Warning(e, $"Compute file \"{filePath}\" sha256 failed");
            return "";
        }
    }

    private static async Task<string> Sha256ComputeCoreAsync(Stream stream)
    {
        using var sha256 = SHA256.Create();
        var hash = await sha256.ComputeHashAsync(stream);
        return string.Concat(hash.Select(b => b.ToString("x2")));
    }

    public static string GetFileVersion(string file)
    {
        if (File.Exists(file))
            return FileVersionInfo.GetVersionInfo(file).FileVersion ?? "";

        return "";
    }

    public static void RegisterNetchStartupItem()
    {
        const string TaskName = "Netch Startup";
        var folder = TaskService.Instance.GetFolder("\\");

        if (Global.Settings.RunAtStartup)
        {
            var td = TaskService.Instance.NewTask();

            td.RegistrationInfo.Author = "Netch";
            td.RegistrationInfo.Description = "Netch run at startup.";
            td.Principal.RunLevel = TaskRunLevel.Highest;

            td.Triggers.Add(new LogonTrigger());
            td.Actions.Add(new ExecAction(Global.NetchExecutable));

            td.Settings.ExecutionTimeLimit = TimeSpan.Zero;
            td.Settings.DisallowStartIfOnBatteries = false;
            td.Settings.StopIfGoingOnBatteries = false;
            td.Settings.IdleSettings.StopOnIdleEnd = false;
            td.Settings.IdleSettings.RestartOnIdle = false;
            td.Settings.RunOnlyIfIdle = false;
            td.Settings.Compatibility = TaskCompatibility.V2_1;

            folder.RegisterTaskDefinition(TaskName, td);
        }
        else
        {
            folder.DeleteTask(TaskName, false);
        }
    }

    public static int SubnetToCidr(string value)
    {
        var subnet = IPAddress.Parse(value);
        return SubnetToCidr(subnet);
    }

    public static int SubnetToCidr(IPAddress subnet)
    {
        return subnet.GetAddressBytes().Sum(b => Convert.ToString(b, 2).Count(c => c == '1'));
    }

    public static string GetHostFromUri(string str)
    {
        if (Uri.TryCreate(str, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            return uri.Host.Trim('[', ']');

        str = str.Trim();
        if (str.StartsWith('['))
        {
            var endBracket = str.IndexOf(']');
            if (endBracket > 1)
                return str[1..endBracket];
        }

        var startIndex = str.LastIndexOf('/');
        if (startIndex != -1)
            str = str[(startIndex + 1)..];

        return str.Count(c => c == ':') == 1 ? str[..str.IndexOf(':')] : str;
    }

    /// <summary>
    /// Comma-separated string
    /// </summary>
    /// <param name="str"></param>
    /// <returns></returns>
    public static List<string>? String2List(string? str)
    {
        if (string.IsNullOrWhiteSpace(str))
        {
            return null;
        }

        try
        {
            str = str.Replace(Environment.NewLine, string.Empty);
            return new List<string>(str.Split(',', StringSplitOptions.RemoveEmptyEntries));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Comma-separated string, sorted and then converted to List
    /// </summary>
    /// <param name="str"></param>
    /// <returns></returns>
    public static List<string>? String2ListSorted(string str)
    {
        var lst = String2List(str);
        lst?.Sort();
        return lst;
    }

    public static bool ToBool(object obj)
    {
        try
        {
            return Convert.ToBoolean(obj);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsIpv6(string ip)
    {
        if (IPAddress.TryParse(ip, out var address))
        {
            return address.AddressFamily switch
            {
                AddressFamily.InterNetwork => false,
                AddressFamily.InterNetworkV6 => true,
                _ => false,
            };
        }

        return false;
    }

    /// <summary>
    /// Parse a possibly non-standard URL into scheme, domain, port, and path.
    /// If parsing fails, the entire input is returned as domain, and others are empty or zero.
    /// </summary>
    /// <param name="url">Input URL or string</param>
    /// <returns>(domain, scheme, port, path)</returns>
    public static (string domain, string scheme, int port, string path) ParseUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return ("", "", 0, "");
        }

        // 1. First, try to parse using the standard Uri class.
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            var scheme = uri.Scheme;
            var domain = uri.Host;
            var port = uri.IsDefaultPort ? 0 : uri.Port;
            var path = uri.PathAndQuery;
            return (domain, scheme, port, path);
        }

        // 2. Try to handle more general cases with a regular expression, including non-standard schemes.
        // This regex captures the scheme (optional), authority (host+port), and path (optional).
        var match = Regex.Match(url, @"^(?:([a-zA-Z][a-zA-Z0-9+.-]*):/{2,})?([^/?#]+)([^?#]*)?.*$");

        if (match.Success)
        {
            var scheme = match.Groups[1].Value;
            var authority = match.Groups[2].Value;
            var path = match.Groups[3].Value;

            // Remove userinfo from the authority part.
            var atIndex = authority.LastIndexOf('@');
            if (atIndex > 0)
            {
                authority = authority.Substring(atIndex + 1);
            }

            var (domain, port) = ParseAuthority(authority);

            // If the parsed domain is empty, it means the authority part is malformed, so trigger the fallback.
            if (!string.IsNullOrEmpty(domain))
            {
                return (domain, scheme, port, path);
            }
        }

        // 3. If all of the above fails, execute the final fallback strategy.
        return (url, "", 0, "");
    }

    /// <summary>
    /// Helper function to parse domain and port from the authority part, with correct handling for IPv6.
    /// </summary>
    private static (string domain, int port) ParseAuthority(string authority)
    {
        if (string.IsNullOrEmpty(authority))
        {
            return ("", 0);
        }

        var port = 0;
        var domain = authority;

        // Handle IPv6 addresses, e.g., "[2001:db8::1]:443"
        if (authority.StartsWith('[') && authority.Contains(']'))
        {
            var closingBracketIndex = authority.LastIndexOf(']');
            if (closingBracketIndex < authority.Length - 1 && authority[closingBracketIndex + 1] == ':')
            {
                // Port exists
                var portStr = authority.Substring(closingBracketIndex + 2);
                if (int.TryParse(portStr, out var portNum))
                {
                    port = portNum;
                }
                domain = authority.Substring(0, closingBracketIndex + 1);
            }
            else
            {
                // No port
                domain = authority;
            }
        }
        else // Handle IPv4 or domain names
        {
            var lastColonIndex = authority.LastIndexOf(':');
            // Ensure there are digits after the colon and that this colon is not part of an IPv6 address.
            if (lastColonIndex > 0 && lastColonIndex < authority.Length - 1 && authority.Substring(lastColonIndex + 1).All(char.IsDigit))
            {
                var portStr = authority.Substring(lastColonIndex + 1);
                if (int.TryParse(portStr, out var portNum))
                {
                    port = portNum;
                    domain = authority.Substring(0, lastColonIndex);
                }
            }
        }

        return (domain, port);
    }

    public static Uri? TryUri(string url)
    {
        try
        {
            return new Uri(url);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    public static string UrlDecode(string url)
    {
        try
        {
            return Uri.UnescapeDataString(url);
        }
        catch (UriFormatException)
        {
            return url;
        }
    }

    public static NameValueCollection ParseQueryString(string query) => ParseQueryString(query, null);

    internal static NameValueCollection ParseQueryString(string query, Func<string, string?>? repeatedKey)
    {
        var result = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
        if (query.IsNullOrEmpty()) return result;

        var raw = query.StartsWith('?') ? query[1..] : query;
        foreach (var part in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            // Split only on the first '='. Base64 padding and nested queries belong to the value.
            var separator = part.IndexOf('=');
            if (separator == 0) continue;
            var key = UrlDecode(separator < 0 ? part : part[..separator]);
            var repeated = repeatedKey?.Invoke(key);
            if (separator < 0 && repeated == null) continue;
            var value = separator < 0 ? string.Empty : UrlDecode(part[(separator + 1)..]);

            // Protocol readers compare repeatable options after normalizing units and aliases.
            if (repeated != null)
            {
                result.Add(repeated, value);
                continue;
            }

            key = key.ToLowerInvariant() switch
            {
                "packet-encoding" or "packet_encoding" => "packetEncoding",
                "packet-addr" or "packet_addr" => "packetAddr",
                _ => key
            };
            if (result[key] is not { } previous)
                result.Add(key, value);
            else if (previous != value)
                CheckDuplicateQueryValue(key, previous, value);
        }
        return result;
    }

    internal static string NormalizeQueryKey(string key) =>
        key.Replace("-", "").Replace("_", "").ToLowerInvariant();

    private static void CheckDuplicateQueryValue(string key, string previous, string value)
    {
        // Credentials and paths are case-sensitive. Unknown options keep the first value.
        var field = NormalizeQueryKey(key);
        var conflict = field switch
        {
            "path" or "servicename" or "extra" or "seed" or "key" or "headers" or "spx" or "pqv" or
            "user" or "pass" or "password" or "alpn" or "method" or "grpcuseragent" or
            "fm" or "finalmask" or "plugin" or "pluginopts" or "pluginoptions" or "pbk" or "ech" or "encryption" or
            "obfspassword" or "realm" or "realmid" or "realmurl" or "realmname" or "realmtoken" or "realmopts" => true,
            "type" or "headertype" or "mode" or "host" or "authority" or "peer" or "flow" or "quicsecurity" or
            "sid" or "fp" or "aid" or "alterid" or "scy" or "cipher" or "server" or "port" or
            "uotversion" or "udpovertcpversion" or
            "security" or "tls" or "insecure" or "allowinsecure" or "skipcertverify" or "pcs" or "hpkp" or
            "pinsha256" or "sni" or "servername" or "hostname" or "vcn" or "packetencoding" or "packetaddr" or
            "xudp" or "ed" or "eh" or "udp" or "tfo" or "mptcp" or "uot" or "udpovertcp" or "mtu" or "tti" or "supportx25519mlkem768" or
            "heartbeat" or "heartbeatinterval" or "minpacketsize" or "maxpacketsize" or "obfs" or
            "obfsminpacketsize" or "obfsmaxpacketsize" or "udpoverstream" or "udpoverstreamversion" or
            "udprelaymode" or "congestioncontrol" or "congestioncontroller" or "disablesni" or "reducertt" or
            "hopinterval" or "hopintervalmax" or "idlesessioncheckinterval" or "idlesessiontimeout" or
            "minidlesession" => !previous.Equals(value, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
        if (conflict)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, field,
                "Conflicting values for a share link parameter.");
    }

    public static string UrlEncode(string url)
    {
        return Uri.EscapeDataString(url);
    }

    /// <summary>
    /// GUID
    /// </summary>
    /// <returns></returns>
    public static string GetGuid(bool full = true)
    {
        try
        {
            if (full)
            {
                return Guid.NewGuid().ToString("D");
            }
            else
            {
                return BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0).ToString();
            }
        }
        catch (Exception ex)
        {
            Log.Error(_tag, ex);
        }

        return string.Empty;
    }

    public static string GetTempPath(string filename = "")
    {
        var tempPath = Path.Combine(StartupPath(), "guiTemps");
        if (!Directory.Exists(tempPath))
        {
            Directory.CreateDirectory(tempPath);
        }

        if (filename.IsNullOrEmpty())
        {
            return tempPath;
        }
        else
        {
            return Path.Combine(tempPath, filename);
        }
    }

    public static string StartupPath()
    {
        if (Environment.GetEnvironmentVariable(Constants.LocalAppData) == "1")
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Netch");
        }

        return GetBaseDirectory();
    }

    public static string GetBaseDirectory(string fileName = "")
    {
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);
    }

    /// <summary>
    /// Base64 Encode
    /// </summary>
    /// <param name="plainText"></param>
    /// <param name="removePadding"></param>
    /// <returns></returns>
    public static string Base64Encode(string plainText, bool removePadding = false)
    {
        try
        {
            var plainTextBytes = Encoding.UTF8.GetBytes(plainText);
            var base64 = Convert.ToBase64String(plainTextBytes);
            if (removePadding)
            {
                base64 = base64.TrimEnd('=');
            }
            return base64;
        }
        catch (Exception ex)
        {
            Log.Error(_tag, ex);
        }

        return string.Empty;
    }

    /// <summary>
    /// Base64 Decode
    /// </summary>
    /// <param name="plainText"></param>
    /// <returns></returns>
    public static string Base64Decode(string? plainText)
    {
        try
        {
            if (plainText.IsNullOrEmpty())
            {
                return string.Empty;
            }

            plainText = plainText.Trim()
                .Replace(Environment.NewLine, "")
                .Replace("\n", "")
                .Replace("\r", "")
                .Replace('_', '/')
                .Replace('-', '+')
                .Replace(" ", "");

            if (plainText.Length % 4 > 0)
            {
                plainText = plainText.PadRight(plainText.Length + 4 - (plainText.Length % 4), '=');
            }

            var data = Convert.FromBase64String(plainText);
            return Encoding.UTF8.GetString(data);
        }
        catch (Exception ex)
        {
            Log.Error(_tag, ex);
        }

        return string.Empty;
    }

    public static string ToString(object? obj)
    {
        try
        {
            return obj?.ToString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
