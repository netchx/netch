using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Netch.Models;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Netch.Controllers;

internal sealed record WinDivertTraffic(ulong Upload, ulong Download, long ReceivedAt);

// A session owns only its forwarding process. Killing its job or process tree
// would also kill the independent WFP watcher and remove protection.
internal sealed class WinDivertProcess
{
    private readonly object _sync = new();
    private readonly IPEndPoint _upstream;
    private readonly ushort _port;
    private readonly IReadOnlyList<IPNetwork> _networks;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _forwardingEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Process _process = new();
    private Task? _completion;
    private Task? _stop;
    private volatile bool _running;
    private volatile WinDivertTraffic? _traffic;
    internal WinDivertTraffic? Traffic => IsRunning && _traffic is { } sample &&
        Environment.TickCount64 - sample.ReceivedAt < 3000 ? sample : null;
    private volatile bool _guardFailed;
    private volatile int _pid;
    private readonly object _commands = new();
    private ulong _sequence;
    private sealed record Pending(ulong Id, TaskCompletionSource<string> Reply);
    private volatile Pending? _pending;
    private string? _diagnostic;

    internal WinDivertGuard Guard { get; } = new();
    internal bool Owns(int pid) => pid > 0 && (IsRunning && (_pid == pid || Guard.WatchPid == pid) || Guard.Owns(pid));

    // Only one RPC at a time. The stdout reader runs on the thread pool so a
    // UI-thread edit cannot deadlock waiting for the acknowledgement.
    internal string Command(string method, ulong arg = 0, WDSocksRules? rules = null)
    {
        lock (_commands)
        {
            if (!IsRunning)
                throw new MessageException(i18N.Translate("WDSocks exited unexpectedly."));
            var pending = new Pending(++_sequence, new(TaskCreationOptions.RunContinuationsAsynchronously));
            var request = JsonSerializer.Serialize(new WDSocksCommand(pending.Id, method, arg, rules), CoreJson.Default.WDSocksCommand);
            _pending = pending;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                _process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token).GetAwaiter().GetResult();
                return pending.Reply.Task.WaitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException)
            {
                // A lost acknowledgement leaves the active rule revision unknown.
                // Never keep presenting the old snapshot as a running session.
                if (rules != null)
                    _forwardingEnded.TrySetResult();
                throw new MessageException(i18N.Translate("WDSocks control channel is unavailable."));
            }
            finally { _pending = null; }
        }
    }

    private void ReadReply(string line)
    {
        var pending = _pending;
        var end = line.IndexOf(' ', 6);
        if (pending != null && end > 6 && ulong.TryParse(line.AsSpan(6, end - 6), out var id) && id == pending.Id)
            pending.Reply.TrySetResult(line[(end + 1)..]);
    }

    internal string SessionId => Guard.SessionId;
    internal bool IsRunning => _running && !_forwardingEnded.Task.IsCompleted;
    internal Task Completion => _completion ?? Task.CompletedTask;
    internal Task ForwardingEnded => _forwardingEnded.Task;

    internal WinDivertProcess(SocksServer listener, IReadOnlyList<IPNetwork> networks,
        ushort port = EnvironmentChecker.WinDivertPort)
    {
        _port = port;
        _upstream = new IPEndPoint(IPAddress.Parse(listener.Address), listener.Port);
        _networks = networks;
    }

    internal bool ProtectionConfirmed => Guard.ProtectionConfirmed;

    internal async Task StartAsync(ProcessStartInfo info, CancellationToken token, TimeSpan? timeout = null)
    {
        lock (_sync)
        {
            if (_completion != null || _stop != null)
                throw new InvalidOperationException("WDSocks cannot be reused.");
            info.StandardInputEncoding = new UTF8Encoding(false);
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
            _process.StartInfo = info;
            Guard.ExecutablePath = info.FileName;
            try
            {
                token.ThrowIfCancellationRequested();
                if (!_process.Start())
                    throw new MessageException(i18N.Translate("WDSocks failed to start."));
                _pid = _process.Id;
            }
            catch
            {
                _process.Dispose();
                throw;
            }
            finally
            {
                info.Environment.Remove("WDSOCKS_USER");
                info.Environment.Remove("WDSOCKS_PASS");
            }
            _completion = Task.Run(ObserveAsync);
        }

        try
        {
            var ready = await _ready.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15), token);
            token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (!ready || _stop != null || _forwardingEnded.Task.IsCompleted || _process.HasExited)
                    throw new MessageException(i18N.Translate("WDSocks did not confirm its listener and protection process.") +
                        (_diagnostic == null ? "" : $" ({_diagnostic})"));
                _running = true;
            }
        }
        catch (TimeoutException)
        {
            await StopAsync();
            throw new MessageException(i18N.Translate("Timed out waiting for WDSocks."));
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private async Task ObserveAsync()
    {
        var stdout = ReadAsync(_process.StandardOutput, true);
        var stderr = ReadAsync(_process.StandardError, false);
        try
        {
            await _process.WaitForExitAsync();
            Log.Information("WDSocks exited with code {Code}", _process.ExitCode);
        }
        finally
        {
            _running = false;
            _pending?.Reply.TrySetException(new IOException("WDSocks closed"));
            await Task.WhenAll(stdout, stderr);
            _forwardingEnded.TrySetResult();
            _ready.TrySetResult(false);
        }
    }

    private async Task ReadAsync(StreamReader reader, bool stdout)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                // Only consume the structured status lines. Raw messages can contain credentials.
                if (!stdout)
                {
                    if (line.StartsWith("NETCH_ERROR ", StringComparison.Ordinal) &&
                        line.Length <= 64 && line[12..].All(c => char.IsAsciiDigit(c) || c == ' ' || c is >= 'A' and <= 'Z'))
                    {
                        _diagnostic = line[12..];
                        Log.Warning("WDSocks startup or forwarding failure {Code}", _diagnostic);
                    }
                    continue;
                }
                if (line.StartsWith("REPLY ", StringComparison.Ordinal))
                    ReadReply(line);
                else if (line.StartsWith("TRAFFIC ", StringComparison.Ordinal) && IsRunning)
                    _traffic = ParseTraffic(line, _traffic);
                else if (line.StartsWith("WATCH pid=", StringComparison.Ordinal))
                    Guard.WatchPid = int.TryParse(line.AsSpan(10), out var watcher) && watcher != _pid ? watcher : 0;
                else if (line.StartsWith("GUARD armed pid=", StringComparison.Ordinal))
                    Guard.HoldPid = int.TryParse(line[16..].Split(' ')[0], out var holder) ? holder : 0;
                else if (!_ready.Task.IsCompleted && line.StartsWith("READY ", StringComparison.Ordinal))
                {
                    var valid = MatchesReady(line, _upstream, _networks, _port)
                        && Guard.WatchIsAlive && OwnsListeners(_process.Id, _networks, _port);
                    _ready.TrySetResult(valid);
                }
                else if (line.StartsWith("GUARD failed", StringComparison.Ordinal))
                {
                    _guardFailed = true;
                    _running = false;
                    _forwardingEnded.TrySetResult();
                    _ready.TrySetResult(false);
                    AppEvents.ReportStatus(i18N.Translate("Waiting for protection. Close the target application."));
                }
            }
        }
        catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException or ArgumentException)
        {
            _ready.TrySetResult(false);
        }
    }

    internal static WinDivertTraffic? ParseTraffic(string line, WinDivertTraffic? previous)
    {
        if (line.Split(' ') is not ["TRAFFIC", var sent, var received] ||
            !ulong.TryParse(sent, out var up) || !ulong.TryParse(received, out var down) ||
            (previous != null && (up < previous.Upload || down < previous.Download)))
            return null;
        return new(up, down, Environment.TickCount64);
    }

    internal static bool MatchesReady(string line, IPEndPoint upstream, IReadOnlyList<IPNetwork> networks, ushort port)
    {
        // The default run requests two TCP lanes. A different count or scope is not our startup.
        var expected = $"READY socks={upstream} TCP={port} scope=[{string.Join(" ", networks)}] tcpLanes=2";
        return string.Equals(line, expected, StringComparison.Ordinal);
    }

    internal static bool OwnsListeners(int pid, IReadOnlyList<IPNetwork> networks, ushort port) =>
        networks.Count != 0 && networks.Select(n => n.BaseAddress.AddressFamily).Distinct()
            .All(family => PortHelper.ListenerOwners(port, family).SetEquals([pid]));

    internal Task StopAsync()
    {
        lock (_sync)
            return _stop ??= StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        _running = false;
        _ready.TrySetResult(false);
        if (_completion == null)
        {
            _process.Dispose();
            return;
        }

        try
        {
            // EOF asks the helper to hand off to its guard before closing capture.
            try { lock (_commands) _process.StandardInput.Close(); }
            catch (IOException) { }
            try { await _completion.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                // Keep the upstream alive if a guard commit failed or a watcher was lost.
                AppEvents.ReportStatus(i18N.Translate("Waiting for protection. Close the target application."));
                while (!_completion.IsCompleted)
                {
                    if (!_guardFailed && Guard.WatchIsAlive)
                    {
                        try { _process.Kill(entireProcessTree: false); }
                        catch (InvalidOperationException) { }
                        catch (Win32Exception) { } // Wait for the owned process, never the entire tree.
                        break;
                    }
                    await Task.WhenAny(_completion, Task.Delay(1000));
                }
                await _completion;
            }
        }
        finally { _process.Dispose(); }
    }
}
