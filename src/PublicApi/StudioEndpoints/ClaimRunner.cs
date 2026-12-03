using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Runs a write at most once however many times it is requested: claim (primary key) -> Mindbody call -> record the
/// result on the claim. A second request for the same thing waits for the first one to settle and answers with the
/// first one's result; it never reaches Mindbody.
/// </summary>
public class ClaimRunner
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    /// <summary>A pending claim older than this belongs to a request that died; it is settled from Mindbody.</summary>
    private static readonly TimeSpan PendingIsStaleAfter = TimeSpan.FromSeconds(45);
    /// <summary>A recorded booking older than this is checked against Mindbody before it is replayed.</summary>
    private static readonly TimeSpan DoneNeedsCheckAfter = TimeSpan.FromSeconds(60);

    private readonly StudioStore _store;
    private readonly ILogger<ClaimRunner> _logger;

    public ClaimRunner(StudioStore store, ILogger<ClaimRunner> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <param name="perform">The Mindbody call. It settles its own unknown outcomes (see <see cref="UnknownOutcomeException"/>).</param>
    /// <param name="reconcile">Looks the write up at Mindbody: the result when it exists, null when it does not.</param>
    /// <param name="bookingIdOf">The Mindbody booking id to store on the claim, if the result has one.</param>
    /// <param name="checkRecordedResult">When set, a recorded result that is no longer fresh is replayed only while reconcile still finds it.</param>
    public async Task<T> RunAsync<T>(string kind, string key, string userName,
        Func<CancellationToken, Task<T>> perform,
        Func<CancellationToken, Task<T?>> reconcile,
        Func<T, long?> bookingIdOf,
        bool checkRecordedResult,
        CancellationToken ct) where T : class
    {
        var missing = 0;
        while (true)
        {
            if (ct.IsCancellationRequested) break;
            if (await _store.TryInsertAsync(kind, key, userName))
            {
                try
                {
                    var result = await perform(ct);
                    await _store.CompleteAsync(kind, key, bookingIdOf(result), JsonSerializer.Serialize(result));
                    return result;
                }
                catch (UnknownOutcomeException)
                {
                    throw; // the claim stays pending; the next request settles it from Mindbody
                }
                catch
                {
                    await _store.DeleteAsync(kind, key); // refused: release, so a corrected request can try again
                    throw;
                }
            }

            var row = await _store.GetAsync(kind, key);
            if (row is null)
            {
                // released between our insert and our read; try again (bounded, in case the insert fails for another reason)
                if (++missing > 5)
                    throw new StudioException(503, "studio_unavailable", "The booking could not be recorded; please try again.");
                continue;
            }

            var age = DateTime.UtcNow - row.CreatedUtc;
            if (row.State == StudioClaim.Done && row.ResultJson is not null)
            {
                if (checkRecordedResult && age > DoneNeedsCheckAfter)
                {
                    var still = await reconcile(ct);
                    if (still is null)
                    {
                        await _store.DeleteAsync(kind, key); // cancelled elsewhere: this is a new request
                        continue;
                    }
                }
                return JsonSerializer.Deserialize<T>(row.ResultJson)!;
            }

            if (age > PendingIsStaleAfter)
            {
                _logger.LogWarning("Settling stale {Kind} claim {Key} from Mindbody", kind, key);
                var found = await reconcile(ct);
                if (found is not null)
                {
                    await _store.CompleteAsync(kind, key, bookingIdOf(found), JsonSerializer.Serialize(found));
                    return found;
                }
                await _store.DeleteAsync(kind, key);
                continue;
            }

            try
            {
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        throw new StudioException(409, "in_progress",
            "The same request is still being processed; it has not failed. Please retry shortly.");
    }
}
