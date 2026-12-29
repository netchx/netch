using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Netch.Enums;

namespace Netch.Services;

public sealed record FeedResult(UpdateManifest Manifest, bool Cached);

public sealed class UpdateFeed
{
    private const string Site = "https://netchx.github.io/updates/v1/";
    private const string Raw = "https://raw.githubusercontent.com/netchx/NetchX.github.io/main/docs/public/updates/v1/";
    private readonly string _directory;
    private readonly Dictionary<string, Dictionary<string, string>> _keys;
    private sealed record Entry(SignedEnvelope Envelope, string Address, string? Etag);
    private readonly record struct Snapshot(Entry Entry, UpdateManifest Manifest);
    private readonly Lock _gate = new();

    public UpdateFeed(string directory)
    {
        _directory = directory;
        using var stream = typeof(UpdateFeed).Assembly.GetManifestResourceStream("Netch.UpdateKeys") ?? throw new IOException();
        _keys = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream) ?? throw new JsonException();
    }

    internal UpdateFeed(string directory, Dictionary<string, Dictionary<string, string>> keys)
    {
        _directory = directory;
        _keys = keys;
    }

    private string CachePath(string type) => type is "update" or "cores" or "rules"
        ? Path.Combine(_directory, type + ".json") : throw new ArgumentException(nameof(type));

    // The signed payload is also the durable revision floor, even after expiry.
    private Snapshot? Read(string type)
    {
        var path = CachePath(type);
        if (!File.Exists(path))
            return null;
        var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(path), SignedEnvelope.Json) ?? throw new JsonException();
        return new(entry, entry.Envelope.Verify(type, _keys));
    }

    public UpdateManifest? Restore(string type)
    {
        var snapshot = Read(type);
        snapshot?.Manifest.EnsureCurrent(DateTimeOffset.UtcNow);
        return snapshot?.Manifest;
    }

    private UpdateManifest Accept(string type, Entry entry)
    {
        var document = entry.Envelope.Verify(type, _keys);
        lock (_gate)
        {
            document.EnsureCurrent(DateTimeOffset.UtcNow);
            if (Read(type) is { } previous)
            {
                document.CheckSuccessor(previous.Manifest, entry.Envelope.Payload == previous.Entry.Envelope.Payload);
                if (previous.Entry == entry)
                    return document;
            }

            Directory.CreateDirectory(_directory);
            var path = CachePath(type);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(entry, SignedEnvelope.Json));
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
            return document;
        }
    }

    private static IEnumerable<string> Addresses(string type, DownloadChannel channel, string mirror)
    {
        var file = type + ".json";
        if (channel != DownloadChannel.GitHubMirror)
        {
            yield return Site + file;
            yield return Raw + file;
        }
        if (channel is DownloadChannel.GitHubMirror or DownloadChannel.Auto &&
            GitHubRateLimitPolicy.TryNormalizeHttpsUrl(mirror, out var prefix))
            yield return prefix.TrimEnd('/') + "/" + Raw + file;
    }

    public async Task<FeedResult> FetchAsync(string type, HttpClient client, DownloadChannel channel,
        string mirror, CancellationToken token = default)
    {
        var previous = Read(type);
        foreach (var address in Addresses(type, channel, mirror))
        {
            token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (previous?.Entry.Address == address &&
                EntityTagHeaderValue.TryParse(previous.Value.Entry.Etag, out var etag))
                request.Headers.IfNoneMatch.Add(etag);

            Entry entry;
            try
            {
                using var response = await client.SendAsync(request, token);
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    if (request.Headers.IfNoneMatch.Count == 0 || previous == null)
                        throw new InvalidDataException("Unexpected 304.");
                    entry = previous.Value.Entry;
                }
                else
                {
                    response.EnsureSuccessStatusCode();
                    var bytes = await response.Content.ReadAsByteArrayAsync(token);
                    var envelope = JsonSerializer.Deserialize<SignedEnvelope>(bytes, SignedEnvelope.Json) ?? throw new JsonException();
                    entry = new(envelope, address, response.Headers.ETag?.ToString());
                }
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or TimeoutException)
            {
                Log.Debug(e, "Update source unavailable: {Address}", address);
                continue;
            }
            token.ThrowIfCancellationRequested();
            return new(Accept(type, entry), false);
        }

        token.ThrowIfCancellationRequested();
        return Restore(type) is { } cached ? new(cached, true) : throw new HttpRequestException("Update source unavailable.");
    }
}
