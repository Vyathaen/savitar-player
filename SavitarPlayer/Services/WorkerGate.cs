namespace SavitarPlayer.Services;

/// <summary>
/// A one-at-a-time gate around a worker process that can be shut down while a
/// call is still inside it.
///
/// <see cref="SemaphoreSlim.Dispose"/> under a caller that is between
/// <c>WaitAsync</c> and <c>Release</c> turns that caller's own cleanup into an
/// <see cref="ObjectDisposedException"/>. The translator used to do exactly that:
/// the window closed, disposed the session, and an in-flight translate threw from
/// its <c>finally</c> on a thread nobody was watching. So the order is fixed here:
/// closing refuses new work, the owner stops the worker (which unblocks whoever
/// is waiting on it), and the semaphore is disposed only once the gate has come
/// back quiet. A gate that never came quiet is left undisposed on purpose - a
/// <see cref="SemaphoreSlim"/> is a managed object that only allocates a handle
/// if someone asks for <see cref="SemaphoreSlim.AvailableWaitHandle"/>, so
/// leaking one costs nothing and makes a late <c>Release</c> harmless (0.60.6).
/// </summary>
public sealed class WorkerGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _closed;

    /// <summary>True once shutdown has begun; no new work is accepted after that.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>
    /// Runs <paramref name="work"/> alone. Refused before it starts and again
    /// once it holds the gate, because a close can land while this call queues.
    /// </summary>
    public async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            return await work(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Refuses new work from now on. False when shutdown had already begun, so a
    /// second Dispose is a no-op.
    /// </summary>
    public bool BeginClose() => Interlocked.Exchange(ref _closed, 1) == 0;

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for the call inside the gate to
    /// leave, then disposes the semaphore. True when it came back quiet; on false
    /// the semaphore is left alone, so the caller's late release stays harmless.
    /// </summary>
    public bool WaitQuiet(TimeSpan timeout)
    {
        if (!_gate.Wait(timeout))
            return false;

        // Held, not released: the gate is closed, nothing else may enter, and
        // disposing a semaphore we hold cannot race a release.
        _gate.Dispose();
        return true;
    }

    private void ThrowIfClosed()
    {
        if (IsClosed)
            throw new InvalidOperationException("the worker is shutting down");
    }
}
