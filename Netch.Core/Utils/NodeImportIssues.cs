using System.Text.Json;
using Netch.Models;

namespace Netch.Utils;

internal enum SubscriptionIssueKind
{
    InvalidFormat,
    UnsupportedProtocol,
    MissingField,
    InvalidValue,
    UnsupportedOption
}

// Field and detail must be developer-defined labels, never values from a subscription.
internal sealed class SubscriptionParseException(SubscriptionIssueKind kind, string field, string detail)
    : FormatException(detail)
{
    internal SubscriptionIssueKind Kind { get; } = kind;
    internal string Field { get; } = field;
}

// A bare JSON entry may identify a more specific source while decoding its fields.
internal record struct EntryOrigin(string Source, string Protocol = "unknown");

/// <summary>One import attempt. Keep only counts for display, not the input or individual errors.</summary>
public sealed class NodeImportIssues
{
    private readonly Dictionary<SubscriptionIssueKind, int> _counts = [];
    private readonly List<(string Source, int Index)> _locations = [];
    private string? _documentError;

    public int Skipped { get; private set; }

    public string Summary
    {
        get
        {
            if (_documentError != null)
                return i18N.Translate(_documentError);
            if (Skipped == 0)
                return string.Empty;

            var ordered = _counts.OrderByDescending(pair => pair.Value).ToArray();
            var reasons = ordered.Take(2)
                .Select(pair => i18N.TranslateFormat(Label(pair.Key), pair.Value)).ToList();
            if (ordered.Length > 2)
                reasons.Add(i18N.TranslateFormat("other {0}", Skipped - ordered[0].Value - ordered[1].Value));
            var separator = i18N.LangCode is "zh-CN" or "zh-TW" or "ja-JP" ? "、" : ", ";
            return i18N.TranslateFormat("Skipped {0} ({1}).", Skipped, string.Join(separator, reasons));
        }
    }

    private static string Label(SubscriptionIssueKind kind) => kind switch
    {
        SubscriptionIssueKind.UnsupportedProtocol => "unsupported protocol {0}",
        SubscriptionIssueKind.MissingField => "missing fields {0}",
        SubscriptionIssueKind.InvalidValue => "invalid values {0}",
        SubscriptionIssueKind.UnsupportedOption => "unsupported options {0}",
        _ => "invalid format {0}"
    };

    internal void DocumentError(string message, long? line = null)
    {
        _documentError = message;
        Log.Warning("Cannot read node list at line {Line}: {Reason}", line, message);
    }

    internal void Record(string source, int index, string protocol, Exception error)
    {
        // Exception messages from Uri, JSON and YAML parsers may contain credentials.
        var issue = error as SubscriptionParseException;
        var kind = issue?.Kind ?? SubscriptionIssueKind.InvalidFormat;
        _counts[kind] = _counts.GetValueOrDefault(kind) + 1;
        Skipped++;
        Log.Warning("Skipped {Source} #{Index} ({Protocol}): {Kind}, field {Field}, {Reason}",
            source, index, protocol, kind, issue?.Field ?? "-", issue?.Message ?? error.GetType().Name);
    }

    internal void ValidateFields(Server server, string source, int index)
    {
        if (ServerValidator.Validate(server, importing: true) is { } reason)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "node", reason);
        SubscriptionTransport.ValidateFields(server);
        _locations.Add((source, index));
    }

    internal delegate Server? ParseEntry<T>(T item, ref EntryOrigin origin);

    // A structured entry represents at most one server. Routing-only entries
    // return null. A bad entry must not discard its siblings or leak its values.
    internal void ReadEntry<T>(T item, List<Server> result, string source, int index, ParseEntry<T> parse)
    {
        var origin = new EntryOrigin(source);
        try
        {
            var server = parse(item, ref origin);
            if (server == null) return;
            ValidateFields(server, origin.Source, index);
            result.Add(server);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or OverflowException or JsonException)
        {
            Record(origin.Source, index, origin.Protocol, e);
        }
    }

    /// <summary>Run after group and node core preferences have been applied, before publishing any changes.</summary>
    public void FilterByCore(List<Server> candidates, Subscription? subscription = null,
        CancellationToken cancellationToken = default)
    {
        var position = 0;
        candidates.RemoveAll(server =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = _locations[position++];
            try
            {
                ServerValidator.ValidateImportedCore(server, subscription);
                return false;
            }
            catch (SubscriptionParseException e)
            {
                Record(location.Source, location.Index, server.ConfigType.ToString(), e);
                return true;
            }
        });
        _locations.Clear();
        Log.Information("Imported {ServerCount} node(s); skipped {SkippedCount}", candidates.Count, Skipped);
    }
}
