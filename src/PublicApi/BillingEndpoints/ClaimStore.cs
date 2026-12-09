using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Result of a billing operation: either a body or a 4xx/5xx with a reason.</summary>
public record Outcome(int Status, object? Body, string? Error)
{
    public static Outcome Ok(object? body, int status = 200) => new(status, body, null);
    public static Outcome Fail(int status, string error) => new(status, null, error);
    public bool IsSuccess => Status is >= 200 and < 300;
}

/// <summary>
/// Collapses identical in-flight requests (double click, retry) into one Maxio write:
/// claim -> call -> record result. A second identical request waits for and returns the first result;
/// a refused write releases the claim. Scope: this process (the app has no shared claim table).
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan CompletionWindow = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, Claim> _claims = new();

    private sealed class Claim
    {
        public readonly TaskCompletionSource<Outcome> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset CompletedAt;
    }

    public async Task<Outcome> RunAsync(string key, Func<Task<Outcome>> work, CancellationToken ct)
    {
        while (true)
        {
            var mine = new Claim();
            var existing = _claims.GetOrAdd(key, mine);
            if (ReferenceEquals(existing, mine))
            {
                Outcome outcome;
                try { outcome = await work(); }
                catch { _claims.TryRemove(key, out _); mine.Result.TrySetCanceled(); throw; }
                if (!outcome.IsSuccess) _claims.TryRemove(key, out _); // refused: release
                else mine.CompletedAt = DateTimeOffset.UtcNow;
                mine.Result.TrySetResult(outcome);
                return outcome;
            }

            if (existing.Result.Task.IsCompletedSuccessfully && DateTimeOffset.UtcNow - existing.CompletedAt > CompletionWindow)
            {
                _claims.TryRemove(new(key, existing)); // stale: a legitimately later repeat
                continue;
            }
            try
            {
                var o = await existing.Result.Task.WaitAsync(ct);
                if (o.IsSuccess) return o;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            // first request was released: proceed ourselves
        }
    }
}
