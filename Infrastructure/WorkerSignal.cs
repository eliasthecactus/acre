namespace Acre.Infrastructure;

/// <summary>
/// Wakes worker loops early. Web requests never run reconciliation or directory work themselves: they commit
/// their change and signal, and the worker picks it up within a second instead of at its next interval.
/// </summary>
public sealed class WorkerSignal(TimeProvider time)
{
    private readonly SemaphoreSlim reconcile = new(0, 1);
    private readonly SemaphoreSlim sync = new(0, 1);
    private readonly SemaphoreSlim access = new(0, 1);

    public void RequestReconcile() => Release(reconcile);
    public void RequestSync() => Release(sync);
    public void RequestAccess() => Release(access);

    internal Task WaitReconcileAsync(TimeSpan delay, CancellationToken ct) => WaitAsync(reconcile, delay, ct);
    internal Task WaitSyncAsync(TimeSpan delay, CancellationToken ct) => WaitAsync(sync, delay, ct);

    internal Task WaitAccessAsync(TimeSpan delay, CancellationToken ct) => WaitAsync(access, delay, ct);

    private async Task WaitAsync(SemaphoreSlim signal, TimeSpan delay, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(delay, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try { await signal.WaitAsync(linked.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    private static void Release(SemaphoreSlim signal)
    {
        try { signal.Release(); }
        catch (SemaphoreFullException) { }
    }
}
