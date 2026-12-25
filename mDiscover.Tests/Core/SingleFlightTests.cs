using mDiscover.Core.Services;

namespace mDiscover.Tests.Core;

public class SingleFlightTests
{
    [Fact]
    public async Task RunAsync_ConcurrentCallsForSameKey_ExecutesFactoryOnce()
    {
        var singleFlight = new SingleFlight<string, string>(StringComparer.OrdinalIgnoreCase);
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        Task<string> factory()
        {
            Interlocked.Increment(ref callCount);
            return gate.Task;
        }

        var ct = TestContext.Current.CancellationToken;
        var tasks = Enumerable.Range(0, 10)
            .Select(i => singleFlight.RunAsync(i % 2 == 0 ? "nas.local" : "NAS.LOCAL", factory, ct))
            .ToArray();

        gate.SetResult("192.168.1.50");
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, callCount);
        Assert.All(results, r => Assert.Equal("192.168.1.50", r));
    }

    [Fact]
    public async Task RunAsync_AfterCompletion_StartsFreshOperation()
    {
        var singleFlight = new SingleFlight<string, int>(StringComparer.OrdinalIgnoreCase);
        var callCount = 0;
        var ct = TestContext.Current.CancellationToken;

        var first = await singleFlight.RunAsync("host.local", () => Task.FromResult(Interlocked.Increment(ref callCount)), ct);
        var second = await singleFlight.RunAsync("host.local", () => Task.FromResult(Interlocked.Increment(ref callCount)), ct);

        Assert.Equal(1, first);
        Assert.Equal(2, second);
    }

    [Fact]
    public async Task RunAsync_CancellingOneWaiter_DoesNotCancelOtherWaiters()
    {
        var singleFlight = new SingleFlight<string, string>(StringComparer.OrdinalIgnoreCase);
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cts = new CancellationTokenSource();
        var waiter1 = singleFlight.RunAsync("printer.local", () => gate.Task, cts.Token);
        var waiter2 = singleFlight.RunAsync("printer.local", () => gate.Task, TestContext.Current.CancellationToken);

        cts.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => waiter1);

        gate.SetResult("10.0.0.5");
        var result = await waiter2;
        Assert.Equal("10.0.0.5", result);
    }
}
