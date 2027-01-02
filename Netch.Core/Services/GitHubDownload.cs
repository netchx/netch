using System.Net;
using Netch.Enums;
using Netch.Models;
using Netch.Utils;

namespace Netch.Services;

public static class GitHubDownload
{
    public static Task<byte[]> FetchRuleAsync(string url, Setting settings, Func<string, Task<byte[]>> fetch,
        CancellationToken cancellationToken = default)
    {
        var channel = settings.DownloadChannel;
        if (channel == DownloadChannel.Auto && !ModeRuleSource.IsCurrent(settings))
            channel = DownloadChannel.Direct;
        return FetchAsync(url, channel, settings.GitHubMirror, fetch, cancellationToken);
    }

    // Retry the whole operation so timeouts during a streamed response are covered too.
    public static async Task<T> FetchAsync<T>(string url, DownloadChannel channel, string mirror,
        Func<string, Task<T>> fetch, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (channel is not (DownloadChannel.Auto or DownloadChannel.GitHubMirror)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host is not ("github.com" or "api.github.com" or "raw.githubusercontent.com")
            || !GitHubRateLimitPolicy.TryNormalizeHttpsUrl(mirror, out var prefix))
        {
            if (channel == DownloadChannel.GitHubMirror)
                throw new HttpRequestException(i18N.Translate("Update source unavailable."));
            return await fetch(url);
        }

        if (channel == DownloadChannel.Auto)
        {
            try
            {
                var result = await fetch(url);
                if (result is not HttpResponseMessage response || response.IsSuccessStatusCode
                    || response.StatusCode == HttpStatusCode.NotModified)
                    return result;
                response.Dispose();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or HttpIOException or TimeoutException or OperationCanceledException)
            {
                Log.Debug(ex, "GitHub transfer failed, retrying via mirror");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await fetch($"{prefix.TrimEnd('/')}/{url}");
    }
}
