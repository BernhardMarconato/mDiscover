using mDiscover.Core.Common;

namespace mDiscover.Tests.Core;

public class SessionCancellationTests
{
    [Fact]
    public void Token_BeforeStartNew_IsCancelled()
    {
        using var session = new SessionCancellation();

        Assert.True(session.Token.IsCancellationRequested);
    }

    [Fact]
    public void StartNew_CreatesActiveTokenAndCancelsPrevious()
    {
        using var session = new SessionCancellation();

        var first = session.StartNew();
        Assert.False(first.IsCancellationRequested);
        Assert.Equal(first, session.Token);

        var second = session.StartNew();
        Assert.True(first.IsCancellationRequested);
        Assert.False(second.IsCancellationRequested);
        Assert.Equal(second, session.Token);
    }

    [Fact]
    public void Cancel_CancelsActiveTokenAndReturnsCancelledTokenAfterwards()
    {
        using var session = new SessionCancellation();

        var token = session.StartNew();
        session.Cancel();

        Assert.True(token.IsCancellationRequested);
        Assert.True(session.Token.IsCancellationRequested);
    }
}
