using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Keeps at most one balance refresh per Spinwheel user. A request that arrives while a refresh is
/// running (a retry from the app, or a request after a 409 "still running") picks that refresh up.
/// Holds no Spinwheel client: callers pass theirs, so pooled connections keep rotating.
/// </summary>
public class RefreshCoordinator
{
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);
    // A refresh nobody has collected for this long is abandoned and a new one is started.
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromHours(1);

    private class UserState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public Pending? Pending;
    }

    private class Pending
    {
        public string ExtRequestId { get; } = Guid.NewGuid().ToString();
        public DateTime StartedUtc { get; } = DateTime.UtcNow;
        public bool Posted;
        public System.Collections.Generic.List<string> CardIds { get; init; } = new();
    }

    private readonly ConcurrentDictionary<string, UserState> _states = new();
    private readonly ILogger<RefreshCoordinator> _logger;
    private readonly TimeSpan _wait;
    private readonly TimeSpan _poll;

    public RefreshCoordinator(ILogger<RefreshCoordinator> logger, TimeSpan? wait = null, TimeSpan? pollInterval = null)
    {
        _logger = logger;
        _wait = wait ?? DefaultWait;
        _poll = pollInterval ?? DefaultPollInterval;
    }

    /// <summary>Starts (or picks up) the user's refresh and waits until its data is ready.</summary>
    public async Task RefreshAsync(SpinwheelClient client, string userId, CancellationToken ct)
    {
        var state = _states.GetOrAdd(userId, _ => new UserState());
        Pending pending;

        await state.Gate.WaitAsync(ct);
        try
        {
            if (state.Pending != null && DateTime.UtcNow - state.Pending.StartedUtc > PendingLifetime)
            {
                state.Pending = null;
            }

            if (state.Pending == null)
            {
                // Only a fresh refresh needs eligibility: once started, the cards may report the refresh as used up.
                var debts = await client.GetDebtsAsync(userId, ct);
                var cards = debts.Where(d => d.SupportsBalanceRefresh).Select(d => d.DebtId).ToList();
                if (cards.Count == 0)
                {
                    throw new DebtApiException(409, "There is nothing to refresh: none of your debts supports a balance refresh.");
                }
                state.Pending = new Pending { CardIds = cards };
            }

            pending = state.Pending;
            if (!pending.Posted)
            {
                try
                {
                    await client.RequestBalanceRefreshAsync(userId, pending.ExtRequestId, pending.CardIds, ct);
                    pending.Posted = true;
                }
                catch (SpinwheelException ex) when (ex.StatusCode == 400 && ex.Message.Contains("already done", StringComparison.OrdinalIgnoreCase))
                {
                    // An earlier attempt of ours reached Spinwheel although we never saw its answer.
                    pending.Posted = true;
                }
                catch (SpinwheelException ex) when (ex.StatusCode is >= 400 and < 500 && ex.StatusCode != 429)
                {
                    Discard(state, pending);
                    throw ex.ToApiException("Balance refresh was rejected");
                }
                // Any other failure keeps the pending refresh: the next request retries it under the same id.
            }
        }
        finally
        {
            state.Gate.Release();
        }

        await WaitUntilReadyAsync(client, state, userId, pending, ct);
    }

    private async Task WaitUntilReadyAsync(SpinwheelClient client, UserState state, string userId, Pending pending, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + _wait;
        while (true)
        {
            try
            {
                var statuses = await client.GetRefreshStatusesAsync(userId, pending.ExtRequestId, ct);
                if (statuses.Count > 0 && statuses.All(s => s != "IN_PROGRESS"))
                {
                    if (statuses.Any(s => s == "FAILED"))
                    {
                        _logger.LogWarning("Part of balance refresh {ExtRequestId} failed", pending.ExtRequestId);
                    }
                    await state.Gate.WaitAsync(ct);
                    try { Discard(state, pending); } finally { state.Gate.Release(); }
                    return;
                }
            }
            catch (SpinwheelException ex) when (ex.StatusCode == 404)
            {
                // Spinwheel has no such refresh: drop it so the next request starts a new one.
                await state.Gate.WaitAsync(ct);
                try { Discard(state, pending); } finally { state.Gate.Release(); }
                throw ex.ToApiException("Balance refresh could not be tracked");
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new DebtApiException(409, "The refresh is still running; request again shortly to pick it up.");
            }
            await Task.Delay(remaining < _poll ? remaining : _poll, ct);
        }
    }

    // Caller holds the gate.
    private void Discard(UserState state, Pending pending)
    {
        if (ReferenceEquals(state.Pending, pending)) state.Pending = null;
    }
}
