namespace mDiscover.Core.Common;

/// <summary>
/// Manages a thread-safe <see cref="CancellationTokenSource"/> lifecycle for a discovery session.
/// </summary>
public sealed class SessionCancellation : IDisposable
{
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Gets the active session's <see cref="CancellationToken"/>, or an already-cancelled token if no session is active.
    /// </summary>
    public CancellationToken Token
    {
        get
        {
            var cts = Volatile.Read(ref _cts);
            if (cts == null)
            {
                return new CancellationToken(canceled: true);
            }

            try
            {
                return cts.Token;
            }
            catch (ObjectDisposedException)
            {
                return new CancellationToken(canceled: true);
            }
        }
    }

    /// <summary>
    /// Starts a fresh session token, cancelling and disposing any previous session.
    /// </summary>
    public CancellationToken StartNew()
    {
        var next = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _cts, next);
        CancelAndDispose(previous);
        return next.Token;
    }

    /// <summary>
    /// Cancels and disposes the active session token, if any.
    /// </summary>
    public void Cancel()
    {
        var previous = Interlocked.Exchange(ref _cts, null);
        CancelAndDispose(previous);
    }

    public void Dispose() => Cancel();

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
            cts.Dispose();
        }
        catch { }
    }
}
