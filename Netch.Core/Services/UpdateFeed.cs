using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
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
    internal sealed record Entry(SignedEnvelope Envelope, string Address, string? Etag, long Revision = 0);
    private readonly record struct Snapshot(Entry Entry, UpdateManifest Manifest);
    private readonly Lock _gate = new();

    public UpdateFeed(string directory)
    {
        _directory = directory;
        using var stream = typeof(UpdateFeed).Assembly.GetManifestResourceStream("Netch.UpdateKeys") ?? throw new IOException();
        _keys = JsonSerializer.Deserialize(stream, CoreJson.Default.UpdateKeys) ?? throw new JsonException();
    }

    internal UpdateFeed(string directory, Dictionary<string, Dictionary<string, string>> keys)
    {
        _directory = directory;
        _keys = keys;
    }

    private string CachePath(string type) => type is "update" or "cores" or "rules"
        ? Path.Combine(_directory, type + ".json") : throw new ArgumentException(nameof(type));

    // The signed payload is also the durable revision floor, even after expiry.
    private Snapshot? Read(string type, out long floor, bool refreshing = false)
    {
        floor = 0;
        var path = CachePath(type);
        if (!File.Exists(path))
            return null;
        var entry = JsonSerializer.Deserialize(File.ReadAllBytes(path), SignedUpdateJson.Default.Entry) ?? throw new JsonException();
        try
        {
            return new(entry, entry.Envelope.Verify(type, _keys));
        }
        catch (CryptographicException) when (refreshing && entry.Revision > 0)
        {
            // After key retirement, discard the unusable cache and its validators.
            // Its revision can only restrict a new, independently verified response.
            floor = entry.Revision;
            return null;
        }
    }

    public UpdateManifest? Restore(string type)
    {
        var snapshot = Read(type, out _);
        snapshot?.Manifest.EnsureCurrent(DateTimeOffset.UtcNow);
        return snapshot?.Manifest;
    }

    private UpdateManifest Accept(string type, Entry entry)
    {
        var document = entry.Envelope.Verify(type, _keys);
        lock (_gate)
        {
            document.EnsureCurrent(DateTimeOffset.UtcNow);
            entry = entry with { Revision = document.Revision };
            if (Read(type, out var floor, refreshing: true) is { } previous)
            {
                document.CheckSuccessor(previous.Manifest, entry.Envelope.Payload == previous.Entry.Envelope.Payload);
                if (previous.Entry == entry)
                    return document;
            }

            if (document.Revision <= floor)
                throw new InvalidDataException("A newer signed revision is required to recover the update cache.");

            Directory.CreateDirectory(_directory);
            var path = CachePath(type);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(entry, SignedUpdateJson.Default.Entry));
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
        token.ThrowIfCancellationRequested();
        var previous = Read(type, out _, refreshing: true);
        foreach (var address in Addresses(type, channel, mirror))
        {
            token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (previous?.Entry.Address == address && previous.Value.Manifest.ExpiresAt > DateTimeOffset.UtcNow &&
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
                    var envelope = JsonSerializer.Deserialize(bytes, SignedUpdateJson.Default.SignedEnvelope) ?? throw new JsonException();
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
