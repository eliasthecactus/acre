using System.Collections.Concurrent;
using Acre.Data;

namespace Acre.Directory;

/// <summary>How recent a live owner check must be for the purpose at hand.</summary>
public enum Freshness
{
    /// <summary>Periodic re-routing of open reviews.</summary>
    Background,
    /// <summary>Sending an invitation or showing membership.</summary>
    Interactive,
    /// <summary>Accepting a decision: always checked again.</summary>
    Decision
}

public readonly record struct OwnerRequest(DirectorySource Source, string ExternalId);

/// <summary>
/// Live owner status checks against the directories, kept off the database write lock. Callers warm the cache
/// before taking the lock and only read it while holding it, so a slow or unreachable directory never blocks
/// decisions, delivery or administration. Concurrent checks of the same owner share one request; each source
/// gets a small concurrency limit and a circuit breaker so an outage costs one timeout, not one per review.
/// </summary>
public sealed class OwnerDirectory
{
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FailureRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BreakerOpen = TimeSpan.FromMinutes(1);
    private const int BreakerThreshold = 3;
    private const int PerSourceConcurrency = 4;

    private readonly Dictionary<DirectoryKind, IDirectoryConnector> connectors;
    private readonly TimeProvider clock;
    private readonly ConcurrentDictionary<Key, Entry> entries = new();
    private readonly ConcurrentDictionary<Key, Lazy<Task<Entry>>> inflight = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> gates = new();
    private readonly ConcurrentDictionary<long, Breaker> breakers = new();

    internal OwnerDirectory(IEnumerable<IDirectoryConnector> connectors, TimeProvider clock)
    {
        this.connectors = connectors.ToDictionary(c => c.Kind);
        this.clock = clock;
    }

    /// <summary>Refreshes the owners that are not fresh enough. Owners left out when the budget runs out are simply not cached.</summary>
    public async Task WarmAsync(IReadOnlyCollection<OwnerRequest> requests, Freshness freshness, CancellationToken ct, TimeSpan? budget = null)
    {
        if (requests.Count == 0)
            return;
        Prune();
        var now = clock.GetUtcNow();
        var stale = requests.DistinctBy(r => KeyOf(r))
            .Where(r => !entries.TryGetValue(KeyOf(r), out var entry) || NeedsRefresh(entry, freshness, now)).ToArray();
        if (stale.Length == 0)
            return;
        using var limit = budget is { } b ? new CancellationTokenSource(b, clock) : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await Parallel.ForEachAsync(stale, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = linked.Token },
                async (request, token) => await FetchAsync(request, token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The budget ran out; uncached owners stay pending and are retried on the next pass.
        }
    }

    /// <summary>The cached result if it is recent enough for the purpose, otherwise null. Never touches the network.</summary>
    public OwnerLookup? Peek(DirectorySource source, string externalId, Freshness freshness) =>
        entries.TryGetValue(new Key(source.Id, source.Revision, externalId), out var entry) &&
        clock.GetUtcNow() - entry.At <= AcceptAge(freshness) ? entry.Result : null;

    private static TimeSpan RefreshAge(Freshness freshness) => freshness switch
    {
        Freshness.Background => TimeSpan.FromMinutes(15),
        Freshness.Interactive => TimeSpan.FromMinutes(2),
        _ => TimeSpan.Zero
    };

    private static TimeSpan AcceptAge(Freshness freshness) => freshness switch
    {
        Freshness.Background => TimeSpan.FromMinutes(30),
        Freshness.Interactive => TimeSpan.FromMinutes(5),
        _ => TimeSpan.FromMinutes(2)
    };

    private static bool NeedsRefresh(Entry entry, Freshness freshness, DateTimeOffset now)
    {
        var age = now - entry.At;
        return age > RefreshAge(freshness) || (entry.Failed && age > FailureRetry) || freshness == Freshness.Decision;
    }

    private async Task FetchAsync(OwnerRequest request, CancellationToken ct)
    {
        var key = KeyOf(request);
        var shared = inflight.GetOrAdd(key, _ => new Lazy<Task<Entry>>(() => LookupAsync(request)));
        try
        {
            entries[key] = await shared.Value.WaitAsync(ct);
        }
        finally
        {
            if (shared.Value.IsCompleted)
                inflight.TryRemove(new KeyValuePair<Key, Lazy<Task<Entry>>>(key, shared));
        }
    }

    // Not bound to any caller's token: a shared lookup must finish for every waiter.
    private async Task<Entry> LookupAsync(OwnerRequest request)
    {
        var source = request.Source;
        var now = clock.GetUtcNow();
        if (!source.Enabled || !connectors.TryGetValue(source.Kind, out var connector))
            return new Entry(new OwnerLookup(OwnerStatus.Unverified), now, true);
        if (breakers.TryGetValue(source.Id, out var breaker) && breaker.OpenUntil > now)
            return new Entry(new OwnerLookup(OwnerStatus.Unverified), now, true);

        var gate = gates.GetOrAdd(source.Id, _ => new SemaphoreSlim(PerSourceConcurrency));
        await gate.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(LookupTimeout, clock);
            var result = await connector.LookupOwnerAsync(source, request.ExternalId, timeout.Token);
            breakers.TryRemove(source.Id, out _);
            return new Entry(result, clock.GetUtcNow(), false);
        }
        catch (Exception error) when (error is DirectoryFailure or OperationCanceledException)
        {
            // A timeout, permission error or throttled response is Unverified, never Missing.
            var failed = clock.GetUtcNow();
            breakers.AddOrUpdate(source.Id, _ => new Breaker(1, DateTimeOffset.MinValue),
                (_, current) => current.Failures + 1 >= BreakerThreshold
                    ? new Breaker(0, failed + BreakerOpen) : current with { Failures = current.Failures + 1 });
            return new Entry(new OwnerLookup(OwnerStatus.Unverified), failed, true);
        }
        finally
        {
            gate.Release();
        }
    }

    private void Prune()
    {
        var cutoff = clock.GetUtcNow() - TimeSpan.FromHours(1);
        foreach (var (key, entry) in entries)
            if (entry.At < cutoff)
                entries.TryRemove(new KeyValuePair<Key, Entry>(key, entry));
    }

    private static Key KeyOf(OwnerRequest request) => new(request.Source.Id, request.Source.Revision, request.ExternalId);

    private readonly record struct Key(long SourceId, long Revision, string ExternalId);
    private sealed record Entry(OwnerLookup Result, DateTimeOffset At, bool Failed);
    private sealed record Breaker(int Failures, DateTimeOffset OpenUntil);
}
