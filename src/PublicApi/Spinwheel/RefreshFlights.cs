using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// At most one balance refresh runs per shopper inside this process. A request that arrives while one
/// is running (the mobile app resending after its own timeout, a second device) waits on the same run
/// instead of starting another. The entry disappears when the run ends, so nothing outlives it; across
/// restarts, the refresh id stored on the shopper's link is what lets the next request pick it up.
/// </summary>
public sealed class RefreshFlights
{
    private readonly ConcurrentDictionary<string, Lazy<Task<RefreshOutcome>>> _runs = new(StringComparer.Ordinal);

    /// <summary>
    /// Joins the shopper's running refresh, or starts <paramref name="start"/>. The run does not observe
    /// any caller's cancellation: a caller that hangs up must not cut a refresh Spinwheel is carrying out.
    /// </summary>
    public Task<RefreshOutcome> JoinOrStart(string key, Func<Task<RefreshOutcome>> start)
    {
        while (true)
        {
            var candidate = new Lazy<Task<RefreshOutcome>>(
                () => Task.Run(start), LazyThreadSafetyMode.ExecutionAndPublication);
            var lazy = _runs.GetOrAdd(key, candidate);
            var run = lazy.Value;

            if (ReferenceEquals(lazy, candidate))
            {
                // We started it: drop the entry once it ends, and only that entry.
                _ = run.ContinueWith(
                    _ => _runs.TryRemove(new KeyValuePair<string, Lazy<Task<RefreshOutcome>>>(key, candidate)),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return run;
            }

            if (!run.IsCompleted)
            {
                return run;
            }
            // A finished run whose cleanup has not happened yet: remove it and start afresh.
            _runs.TryRemove(new KeyValuePair<string, Lazy<Task<RefreshOutcome>>>(key, lazy));
        }
    }
}

/// <summary>How a refresh run ended.</summary>
public sealed class RefreshOutcome
{
    public RefreshOutcomeKind Kind { get; init; }
    public IReadOnlyList<DebtEndpoints.DebtDto> Debts { get; init; } = Array.Empty<DebtEndpoints.DebtDto>();

    public static RefreshOutcome Ready(IReadOnlyList<DebtEndpoints.DebtDto> debts) => new() { Kind = RefreshOutcomeKind.Ready, Debts = debts };
    public static readonly RefreshOutcome StillRunning = new() { Kind = RefreshOutcomeKind.StillRunning };
}

public enum RefreshOutcomeKind
{
    Ready,
    StillRunning,
}
