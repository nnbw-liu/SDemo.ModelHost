using SDemo.ModelHost.Contracts;

namespace SDemo.ModelHost.Core;

public sealed class LocalSchedulerOptions
{
    /// <summary>同一本地别名的并行请求数（默认 1，避免单模型抢占显存/内存）。</summary>
    public int ConcurrencyPerAlias { get; init; } = 1;

    /// <summary>全局排队上限（不含正在执行）。</summary>
    public int MaxQueuedTotal { get; init; } = 64;

    /// <summary>单个 app 排队上限。</summary>
    public int MaxQueuedPerApp { get; init; } = 8;
}

/// <summary>
/// 本地模型请求调度：按别名分队列，优先级（chat 0 &lt; embedding/rerank 1 &lt; asr/batch 2）
/// + 先进先出稳定顺序；支持排队上限背压与取消排队项。
/// </summary>
public sealed class LocalRequestScheduler
{
    private readonly LocalSchedulerOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _queuedPerApp = new(StringComparer.Ordinal);
    private int _queuedTotal;
    private long _sequence;

    public LocalRequestScheduler(LocalSchedulerOptions? options = null)
    {
        _options = options ?? new LocalSchedulerOptions();
    }

    public static int PriorityFor(string capability) => capability switch
    {
        ModelHostConstants.CapabilityChat => 0,
        ModelHostConstants.CapabilityEmbedding => 1,
        ModelHostConstants.CapabilityRerank => 1,
        _ => 2,
    };

    public async Task<T> RunAsync<T>(
        string aliasId,
        string appId,
        int priority,
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var grant = await AcquireAsync(aliasId, appId, priority, cancellationToken).ConfigureAwait(false);
        try
        {
            return await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Release(aliasId);
            grant.Dispose();
        }
    }

    public (int QueuedTotal, int QueuedForApp) Snapshot(string appId)
    {
        lock (_gate)
        {
            return (_queuedTotal, _queuedPerApp.TryGetValue(appId, out var value) ? value : 0);
        }
    }

    private Task<IDisposable> AcquireAsync(string aliasId, string appId, int priority, CancellationToken cancellationToken)
    {
        Waiter waiter;
        lock (_gate)
        {
            var lane = GetLane(aliasId);
            if (lane.Running < _options.ConcurrencyPerAlias && lane.Queue.Count == 0)
            {
                lane.Running++;
                return Task.FromResult<IDisposable>(new NoopDisposable());
            }

            if (_queuedTotal >= _options.MaxQueuedTotal)
            {
                throw ModelHostException.Busy("本地模型排队已满，请稍后重试。");
            }

            var appQueued = _queuedPerApp.TryGetValue(appId, out var current) ? current : 0;
            if (appQueued >= _options.MaxQueuedPerApp)
            {
                throw ModelHostException.Busy("该应用的本地模型排队已满，请稍后重试。");
            }

            waiter = new Waiter(aliasId, appId, priority, _sequence++);
            lane.Queue.Add(waiter);
            lane.Queue.Sort(static (left, right) =>
            {
                var byPriority = left.Priority.CompareTo(right.Priority);
                return byPriority != 0 ? byPriority : left.Sequence.CompareTo(right.Sequence);
            });
            _queuedTotal++;
            _queuedPerApp[appId] = appQueued + 1;
        }

        var registration = cancellationToken.Register(() => CancelWaiter(waiter, cancellationToken));
        return WaitForGrantAsync(waiter, registration);
    }

    private static async Task<IDisposable> WaitForGrantAsync(Waiter waiter, CancellationTokenRegistration registration)
    {
        try
        {
            await waiter.Granted.Task.ConfigureAwait(false);
            return new Grant(registration);
        }
        catch
        {
            registration.Dispose();
            throw;
        }
    }

    private void CancelWaiter(Waiter waiter, CancellationToken token)
    {
        bool removed = false;
        lock (_gate)
        {
            if (waiter.State == WaiterState.Queued)
            {
                var lane = GetLane(waiter.AliasId);
                if (lane.Queue.Remove(waiter))
                {
                    waiter.State = WaiterState.Cancelled;
                    _queuedTotal--;
                    if (_queuedPerApp.TryGetValue(waiter.AppId, out var count))
                    {
                        if (count <= 1)
                        {
                            _queuedPerApp.Remove(waiter.AppId);
                        }
                        else
                        {
                            _queuedPerApp[waiter.AppId] = count - 1;
                        }
                    }

                    removed = true;
                }
            }
        }

        if (removed)
        {
            waiter.Granted.TrySetCanceled(token);
        }
    }

    private void Release(string aliasId)
    {
        Waiter? next = null;
        lock (_gate)
        {
            var lane = GetLane(aliasId);
            lane.Running--;

            while (lane.Queue.Count > 0 && lane.Running < _options.ConcurrencyPerAlias)
            {
                var candidate = lane.Queue[0];
                lane.Queue.RemoveAt(0);
                _queuedTotal--;
                if (_queuedPerApp.TryGetValue(candidate.AppId, out var count))
                {
                    if (count <= 1)
                    {
                        _queuedPerApp.Remove(candidate.AppId);
                    }
                    else
                    {
                        _queuedPerApp[candidate.AppId] = count - 1;
                    }
                }

                if (candidate.State == WaiterState.Queued)
                {
                    candidate.State = WaiterState.Granted;
                    lane.Running++;
                    next = candidate;
                    break;
                }
            }
        }

        next?.Granted.TrySetResult(true);
    }

    private Lane GetLane(string aliasId)
    {
        if (!_lanes.TryGetValue(aliasId, out var lane))
        {
            lane = new Lane();
            _lanes[aliasId] = lane;
        }

        return lane;
    }

    private enum WaiterState
    {
        Queued,
        Granted,
        Cancelled,
    }

    private sealed class Lane
    {
        public int Running { get; set; }

        public List<Waiter> Queue { get; } = [];
    }

    private sealed class Waiter(string aliasId, string appId, int priority, long sequence)
    {
        public string AliasId { get; } = aliasId;

        public string AppId { get; } = appId;

        public int Priority { get; } = priority;

        public long Sequence { get; } = sequence;

        public WaiterState State { get; set; } = WaiterState.Queued;

        public TaskCompletionSource<bool> Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class Grant(CancellationTokenRegistration registration) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            registration.Dispose();
        }
    }
}
