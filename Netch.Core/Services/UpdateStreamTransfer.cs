using System.Diagnostics;
using Netch.Utils;

namespace Netch.Services;

public readonly record struct UpdateStreamProgress(double Percent, long BytesReceived, long? TotalBytes, ulong BytesPerSecond);

public sealed class UpdateStreamTransfer(TimeSpan idleTimeout)
{
    private readonly object _gate = new();
    private TaskCompletionSource? _paused;
    private CancellationTokenSource? _readDeadline;

    public bool IsPaused
    {
        get { lock (_gate) return _paused != null; }
    }

    public void TogglePause()
    {
        lock (_gate)
        {
            if (_paused == null)
            {
                _paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _readDeadline?.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            else
            {
                _paused.TrySetResult();
                _paused = null;
                _readDeadline?.CancelAfter(idleTimeout);
            }
        }
    }

    public async Task CopyAsync(Stream source, Stream target, long? total, Action<UpdateStreamProgress> report,
        CancellationToken token, long? expectedSize = null)
    {
        if (expectedSize != null && total != null && total != expectedSize)
            throw new InvalidDataException(i18N.Translate("Download size or SHA-256 mismatch."));
        total ??= expectedSize;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = new byte[81920];
        var received = 0L;
        var sampledBytes = 0L;
        var sample = Stopwatch.StartNew();
        report(new UpdateStreamProgress(total > 0 ? 0 : -1, 0, total, 0));

        while (true)
        {
            sample.Stop();
            await WaitWhilePausedAsync(token);
            sample.Start();
            int count;
            try
            {
                lock (_gate)
                {
                    _readDeadline = deadline;
                    if (_paused == null)
                        deadline.CancelAfter(idleTimeout);
                }
                count = await source.ReadAsync(buffer.AsMemory(), deadline.Token);
            }
            catch (IOException ex)
            {
                // Only reads are network operations. Local writes must not trigger a mirror retry.
                throw new HttpRequestException(ex.Message, ex);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException(i18N.Translate("The download stopped receiving data. Try again."));
            }
            finally
            {
                lock (_gate)
                {
                    _readDeadline = null;
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }

            sample.Stop();
            await WaitWhilePausedAsync(token);
            sample.Start();
            if (count == 0)
                break;
            if (expectedSize is { } limit && count > limit - received)
                throw new InvalidDataException(i18N.Translate("Download size or SHA-256 mismatch."));
            await target.WriteAsync(buffer.AsMemory(0, count), token);
            received += count;
            var elapsed = sample.Elapsed.TotalSeconds;
            if (elapsed >= 0.25)
            {
                report(new UpdateStreamProgress(Percent(), received, total, (ulong)((received - sampledBytes) / elapsed)));
                sampledBytes = received;
                sample.Restart();
            }
        }

        if (total is { } length && received < length)
            throw new HttpRequestException(i18N.Translate("The download ended before all data was received."));
        report(new UpdateStreamProgress(100, received, total, 0));

        double Percent() => total > 0 ? Math.Clamp(received * 100.0 / total.Value, 0, 100) : -1;
    }

    private async Task WaitWhilePausedAsync(CancellationToken token)
    {
        Task? pause;
        lock (_gate)
            pause = _paused?.Task;
        if (pause != null)
            await pause.WaitAsync(token);
        token.ThrowIfCancellationRequested();
    }
}
