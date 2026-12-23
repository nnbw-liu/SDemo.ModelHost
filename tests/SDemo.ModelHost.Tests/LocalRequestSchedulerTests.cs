using System.Collections.Concurrent;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;

namespace SDemo.ModelHost.Tests;

public sealed class LocalRequestSchedulerTests
{
    [Fact]
    public async Task Priority_OrdersWaitingRequests_HighBeforeLow()
    {
        var scheduler = new LocalRequestScheduler(new LocalSchedulerOptions
        {
            ConcurrencyPerAlias = 1,
            MaxQueuedTotal = 8,
            MaxQueuedPerApp = 4,
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentQueue<string>();

        var first = scheduler.RunAsync("m", "app", 0, async _ =>
        {
            entered.SetResult();
            await release.Task;
            order.Enqueue("first");
            return 1;
        }, CancellationToken.None);
        await entered.Task;

        var low = scheduler.RunAsync("m", "app", 2, _ =>
        {
            order.Enqueue("low");
            return Task.FromResult(2);
        }, CancellationToken.None);
        var high = scheduler.RunAsync("m", "app", 0, _ =>
        {
            order.Enqueue("high");
            return Task.FromResult(3);
        }, CancellationToken.None);

        Assert.Equal(2, scheduler.Snapshot("app").QueuedTotal);
        release.SetResult();
        await Task.WhenAll(first, low, high);
        Assert.Equal(["first", "high", "low"], order.ToArray());
        Assert.Equal(0, scheduler.Snapshot("app").QueuedTotal);
    }

    [Fact]
    public async Task QueueFull_ThrowsBusy()
    {
        var scheduler = new LocalRequestScheduler(new LocalSchedulerOptions
        {
            ConcurrencyPerAlias = 1,
            MaxQueuedTotal = 1,
            MaxQueuedPerApp = 4,
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = scheduler.RunAsync("m", "app", 0, async _ =>
        {
            entered.SetResult();
            await release.Task;
            return 1;
        }, CancellationToken.None);
        await entered.Task;

        var second = scheduler.RunAsync("m", "app", 0, _ => Task.FromResult(2), CancellationToken.None);
        var ex = await Assert.ThrowsAsync<ModelHostException>(() =>
            scheduler.RunAsync("m", "app", 0, _ => Task.FromResult(3), CancellationToken.None));
        Assert.Equal(ModelHostErrorCodes.Busy, ex.Code);

        release.SetResult();
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task CancellingQueuedRequest_RemovesItAndFreesSlot()
    {
        var scheduler = new LocalRequestScheduler(new LocalSchedulerOptions
        {
            ConcurrencyPerAlias = 1,
            MaxQueuedTotal = 1,
            MaxQueuedPerApp = 4,
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = scheduler.RunAsync("m", "app", 0, async _ =>
        {
            entered.SetResult();
            await release.Task;
            return 1;
        }, CancellationToken.None);
        await entered.Task;

        using var cts = new CancellationTokenSource();
        var cancelled = scheduler.RunAsync("m", "app", 0, _ => Task.FromResult(2), cts.Token);
        Assert.Equal(1, scheduler.Snapshot("app").QueuedTotal);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(0, scheduler.Snapshot("app").QueuedTotal);

        var third = scheduler.RunAsync("m", "app", 0, _ => Task.FromResult(3), CancellationToken.None);
        release.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(3, await third);
    }
}
