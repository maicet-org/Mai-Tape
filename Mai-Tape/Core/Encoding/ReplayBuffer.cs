namespace MaiTape.Core.Encoding;

internal sealed record ReplayFragment(
    byte[] Data,
    long DurationHns,
    long StreamOffset,
    DateTimeOffset CapturedAtUtc);

internal sealed record ReplayBufferSnapshot(
    byte[] InitSegment,
    IReadOnlyList<ReplayFragment> Fragments,
    long EstimatedDurationHns,
    long TotalBytes);

internal sealed class ReplayBuffer
{
    public const long HnsPerSecond = 10_000_000L;
    private const long TrimCushionHns = 4L * HnsPerSecond;
    private const long MaxTotalBytesCap = 1024L * 1024L * 1024L; // 1 GB tope de seguridad

    private readonly object _lock = new();
    private readonly Queue<ReplayFragment> _fragments = new();
    private readonly List<TaskCompletionSource<bool>> _fragmentWaiters = new();

    private byte[]? _initSegment;
    private long _totalFragmentBytes;
    private long _totalDurationHns;
    private long _maxDurationHns;
    private long _fragmentSequence;

    public ReplayBuffer(int maxDurationSeconds)
    {
        int clamped = Math.Clamp(maxDurationSeconds, 10, 180);
        _maxDurationHns = clamped * HnsPerSecond;
    }

    public long CurrentSequence
    {
        get
        {
            lock (_lock)
            {
                return _fragmentSequence;
            }
        }
    }

    public void SetInitSegment(byte[] initSegment)
    {
        if (initSegment.Length == 0)
        {
            return;
        }

        lock (_lock)
        {
            _initSegment = initSegment;
            _fragments.Clear();
            _totalFragmentBytes = 0;
            _totalDurationHns = 0;
        }
    }

    public void AddFragment(byte[] data, long durationHns, long streamOffset)
    {
        if (data.Length == 0)
        {
            return;
        }

        long normalizedDuration = Math.Max(100_000L, durationHns);
        var fragment = new ReplayFragment(data, normalizedDuration, streamOffset, DateTimeOffset.UtcNow);

        List<TaskCompletionSource<bool>>? waitersToNotify = null;
        lock (_lock)
        {
            if (_initSegment is null)
            {
                return;
            }

            _fragments.Enqueue(fragment);
            _totalFragmentBytes += fragment.Data.Length;
            _totalDurationHns += fragment.DurationHns;
            _fragmentSequence++;

            TrimLocked();

            if (_fragmentWaiters.Count > 0)
            {
                waitersToNotify = [.. _fragmentWaiters];
                _fragmentWaiters.Clear();
            }
        }

        if (waitersToNotify is not null)
        {
            foreach (TaskCompletionSource<bool> waiter in waitersToNotify)
            {
                waiter.TrySetResult(true);
            }
        }
    }

    public void UpdateMaxDurationSeconds(int seconds)
    {
        int clamped = Math.Clamp(seconds, 10, 180);
        lock (_lock)
        {
            _maxDurationHns = clamped * HnsPerSecond;
            TrimLocked();
        }
    }

    public async Task<bool> WaitForNextFragmentAsync(long afterSequence, TimeSpan timeout, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> tcs;
        lock (_lock)
        {
            if (_fragmentSequence > afterSequence)
            {
                return true;
            }

            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _fragmentWaiters.Add(tcs);
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            using CancellationTokenRegistration reg = timeoutCts.Token.Register(() => tcs.TrySetResult(false));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _fragmentWaiters.Remove(tcs);
            }
        }
    }

    public ReplayBufferSnapshot? TakeSnapshot(int requestedDurationSeconds)
    {
        int clamped = Math.Clamp(requestedDurationSeconds, 10, 180);
        long requestedHns = clamped * HnsPerSecond;

        lock (_lock)
        {
            if (_initSegment is null || _fragments.Count == 0)
            {
                return null;
            }

            ReplayFragment[] all = _fragments.ToArray();
            var selectedReversed = new List<ReplayFragment>(all.Length);

            long accumulatedHns = 0;
            long totalBytes = _initSegment.Length;
            bool targetReached = false;

            // Recorremos desde el más reciente hacia atrás; al alcanzar N segundos incluimos 1 fragmento previo
            // (si existe) para garantizar un keyframe anterior al límite exacto al recortar en el remuxer.
            for (int i = all.Length - 1; i >= 0; i--)
            {
                ReplayFragment frag = all[i];
                selectedReversed.Add(frag);
                accumulatedHns += frag.DurationHns;
                totalBytes += frag.Data.Length;

                if (targetReached)
                {
                    break;
                }

                if (accumulatedHns >= requestedHns)
                {
                    targetReached = true;
                }
            }

            selectedReversed.Reverse();
            return new ReplayBufferSnapshot(_initSegment, selectedReversed, accumulatedHns, totalBytes);
        }
    }

    public void Clear()
    {
        List<TaskCompletionSource<bool>>? waitersToCancel = null;
        lock (_lock)
        {
            _initSegment = null;
            _fragments.Clear();
            _totalFragmentBytes = 0;
            _totalDurationHns = 0;

            if (_fragmentWaiters.Count > 0)
            {
                waitersToCancel = [.. _fragmentWaiters];
                _fragmentWaiters.Clear();
            }
        }

        if (waitersToCancel is not null)
        {
            foreach (TaskCompletionSource<bool> waiter in waitersToCancel)
            {
                waiter.TrySetResult(false);
            }
        }
    }

    private void TrimLocked()
    {
        long keepLimitHns = _maxDurationHns + TrimCushionHns;
        while (_fragments.Count > 1)
        {
            ReplayFragment oldest = _fragments.Peek();
            bool exceedsTime = (_totalDurationHns - oldest.DurationHns) >= keepLimitHns;
            bool exceedsBytes = _totalFragmentBytes > MaxTotalBytesCap;

            if (!exceedsTime && !exceedsBytes)
            {
                break;
            }

            _fragments.Dequeue();
            _totalFragmentBytes -= oldest.Data.Length;
            _totalDurationHns -= oldest.DurationHns;
        }
    }
}
