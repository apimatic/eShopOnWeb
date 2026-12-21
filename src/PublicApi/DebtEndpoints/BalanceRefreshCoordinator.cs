using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public enum BalanceRefreshResult
{
    /// <summary>Spinwheel finished the refresh; fresh balances can be read from the user.</summary>
    Ready,

    /// <summary>The refresh is still running after the wait limit.</summary>
    StillRunning,

    /// <summary>Spinwheel finished, but every balance refresh failed.</summary>
    Failed,

    /// <summary>Spinwheel never finished the refresh; the next request starts a new one.</summary>
    Abandoned
}

/// <summary>
/// Runs at most one Spinwheel balance refresh per shopper at a time.
/// A refresh is started once and polled in the background; every request for that shopper — including the
/// mobile app's automatic retries — waits on the same refresh instead of starting another. A refresh whose
/// result nobody has collected yet is kept so the next request picks it up. Finished refreshes are dropped once
/// collected, or after <see cref="UnclaimedResultLifetime"/>, so memory stays bounded however long the app runs.
/// </summary>
public sealed class BalanceRefreshCoordinator
{
    public static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRefreshDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UnclaimedResultLifetime = TimeSpan.FromMinutes(15);
    private const int LockStripes = 64;

    private readonly ConcurrentDictionary<string, RefreshOperation> _operations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SpinwheelClient _spinwheel;
    private readonly TimeProvider _time;
    private readonly ILogger<BalanceRefreshCoordinator> _logger;
    private readonly CancellationToken _stopping;

    public BalanceRefreshCoordinator(SpinwheelClient spinwheel, TimeProvider time, IHostApplicationLifetime lifetime,
        ILogger<BalanceRefreshCoordinator> logger)
    {
        _spinwheel = spinwheel;
        _time = time;
        _logger = logger;
        _stopping = lifetime.ApplicationStopping;
    }

    /// <summary>
    /// Starts a refresh for the shopper (or joins the one already running) and waits up to <see cref="WaitLimit"/>.
    /// Throws <see cref="DebtManagerException"/> (409) when none of the shopper's debts supports a refresh.
    /// </summary>
    public async Task<BalanceRefreshResult> RefreshAsync(string buyerId, string spinwheelUserId, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var operation = await GetOrStartAsync(buyerId, spinwheelUserId, cancellationToken);

        var remaining = WaitLimit - _time.GetElapsedTime(started);
        BalanceRefreshResult result;
        try
        {
            result = remaining > TimeSpan.Zero
                ? await operation.Completion.WaitAsync(remaining, _time, cancellationToken)
                : operation.Completion.IsCompleted ? await operation.Completion : throw new TimeoutException();
        }
        catch (TimeoutException)
        {
            return BalanceRefreshResult.StillRunning;
        }

        // Collected: the next request starts a fresh refresh.
        _operations.TryRemove(new KeyValuePair<string, RefreshOperation>(buyerId, operation));
        return result;
    }

    private async Task<RefreshOperation> GetOrStartAsync(string buyerId, string spinwheelUserId, CancellationToken cancellationToken)
    {
        var gate = _locks[(StringComparer.Ordinal.GetHashCode(buyerId) & int.MaxValue) % LockStripes];
        await gate.WaitAsync(cancellationToken);
        try
        {
            RemoveExpired();

            if (_operations.TryGetValue(buyerId, out var existing) && existing.SpinwheelUserId == spinwheelUserId)
            {
                _logger.LogInformation("Picking up Spinwheel balance refresh {ExtRequestId} for a shopper.", existing.ExtRequestId);
                return existing;
            }

            var user = await _spinwheel.GetUserAsync(spinwheelUserId, cancellationToken);
            var cardIds = DebtMapper.Flatten(user).Where(DebtMapper.SupportsBalanceRefresh).Select(d => d.DebtId).ToList();
            if (cardIds.Count == 0)
            {
                throw new DebtManagerException(409,
                    "None of your debts supports a balance refresh, so there is nothing to refresh.");
            }

            var extRequestId = Guid.NewGuid().ToString();
            // Not tied to the caller's request: once Spinwheel accepts the refresh we must remember it,
            // even if the app gave up waiting, so its retry picks this refresh up.
            var initial = await _spinwheel.StartBalanceRefreshAsync(spinwheelUserId, extRequestId, cardIds, _stopping);
            _logger.LogInformation("Started Spinwheel balance refresh {ExtRequestId} for {Count} credit card(s).", extRequestId, cardIds.Count);

            var operation = new RefreshOperation(spinwheelUserId, extRequestId);
            operation.Completion = PollUntilDoneAsync(operation, initial);
            _operations[buyerId] = operation;
            return operation;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<BalanceRefreshResult> PollUntilDoneAsync(RefreshOperation operation, List<SpinwheelRefreshTransaction> transactions)
    {
        var started = _time.GetTimestamp();
        try
        {
            while (true)
            {
                var outcome = Evaluate(transactions);
                if (outcome is not null)
                {
                    _logger.LogInformation("Spinwheel balance refresh {ExtRequestId} finished: {Outcome}.", operation.ExtRequestId, outcome);
                    return Finish(operation, outcome.Value);
                }

                if (_time.GetElapsedTime(started) >= MaxRefreshDuration)
                {
                    _logger.LogWarning("Spinwheel balance refresh {ExtRequestId} did not finish within {Limit}.", operation.ExtRequestId, MaxRefreshDuration);
                    return Finish(operation, BalanceRefreshResult.Abandoned);
                }

                await Task.Delay(PollInterval, _time, _stopping);

                try
                {
                    transactions = await _spinwheel.GetRefreshStatusAsync(operation.SpinwheelUserId, operation.ExtRequestId, _stopping);
                }
                catch (SpinwheelException ex) when (ex.IsNotFound)
                {
                    _logger.LogWarning("Spinwheel has no record of balance refresh {ExtRequestId}.", operation.ExtRequestId);
                    return Finish(operation, BalanceRefreshResult.Abandoned);
                }
                catch (SpinwheelException ex)
                {
                    // Transient: keep polling until the refresh finishes or the time limit is reached.
                    _logger.LogWarning("Polling Spinwheel balance refresh {ExtRequestId} failed: {Reason}", operation.ExtRequestId, ex.Reason);
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return Finish(operation, BalanceRefreshResult.Abandoned);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Polling Spinwheel balance refresh {ExtRequestId} failed unexpectedly.", operation.ExtRequestId);
            return Finish(operation, BalanceRefreshResult.Abandoned);
        }
    }

    private BalanceRefreshResult Finish(RefreshOperation operation, BalanceRefreshResult result)
    {
        operation.FinishedAt = _time.GetTimestamp();
        return result;
    }

    /// <summary>Null while any balance is still being refreshed.</summary>
    private static BalanceRefreshResult? Evaluate(List<SpinwheelRefreshTransaction> transactions)
    {
        if (transactions.Any(t => !IsStatus(t, SpinwheelRefreshTransaction.Completed) && !IsStatus(t, SpinwheelRefreshTransaction.Failed)))
        {
            return null;
        }

        return transactions.Count > 0 && transactions.All(t => IsStatus(t, SpinwheelRefreshTransaction.Failed))
            ? BalanceRefreshResult.Failed
            : BalanceRefreshResult.Ready;
    }

    private static bool IsStatus(SpinwheelRefreshTransaction transaction, string status) =>
        string.Equals(transaction.RefreshTransactionStatus, status, StringComparison.OrdinalIgnoreCase);

    private void RemoveExpired()
    {
        foreach (var entry in _operations)
        {
            var finishedAt = entry.Value.FinishedAt;
            if (finishedAt is not null && _time.GetElapsedTime(finishedAt.Value) > UnclaimedResultLifetime)
            {
                _operations.TryRemove(entry);
            }
        }
    }

    private sealed class RefreshOperation
    {
        public RefreshOperation(string spinwheelUserId, string extRequestId)
        {
            SpinwheelUserId = spinwheelUserId;
            ExtRequestId = extRequestId;
        }

        public string SpinwheelUserId { get; }
        public string ExtRequestId { get; }
        public Task<BalanceRefreshResult> Completion { get; set; } = Task.FromResult(BalanceRefreshResult.Abandoned);

        private long _finishedAt = -1;
        public long? FinishedAt
        {
            get { var value = Interlocked.Read(ref _finishedAt); return value < 0 ? null : value; }
            set => Interlocked.Exchange(ref _finishedAt, value ?? -1);
        }
    }
}
