using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <param name="Value">Null when the outcome is still pending.</param>
/// <param name="Created">True when this call is the one that created the record.</param>
public record GuardedWrite<T>(T? Value, bool Created) where T : class
{
    public static readonly GuardedWrite<T> Pending = new(null, false);
}

/// <summary>
/// Creates a record at the billing provider at most once per reference: claim, then write, then record the result.
/// The provider offers no idempotency key for subscriptions, so the claim in our own database is the actual guard,
/// and a write whose outcome is in doubt is settled by looking its reference up, never by sending it again.
/// </summary>
public class BillingWriteGuard
{
    // Longer than any request may run, so only a crashed owner ever loses an in-progress claim.
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    // How long a write whose connection failed may still land before we accept that it never will.
    public static readonly TimeSpan UnknownGrace = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan SettlementBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private readonly IBillingClaimStore _claims;
    private readonly IBillingGateway _gateway;
    private readonly IAppLogger<BillingWriteGuard> _logger;
    private readonly TimeProvider _time;

    public BillingWriteGuard(IBillingClaimStore claims, IBillingGateway gateway,
        IAppLogger<BillingWriteGuard> logger, TimeProvider time)
    {
        _claims = claims;
        _gateway = gateway;
        _logger = logger;
        _time = time;
    }

    /// <param name="find">Looks the record up at the provider; null means it positively does not exist.</param>
    /// <param name="create">Creates the record at the provider.</param>
    /// <param name="callerToken">Stops waiting, but never abandons a write that has been claimed.</param>
    /// <param name="deadline">The time budget of the whole operation.</param>
    public async Task<GuardedWrite<T>> RunAsync<T>(BillingClaimKind kind, string reference,
        Func<CancellationToken, Task<T?>> find, Func<CancellationToken, Task<T>> create,
        CancellationToken callerToken, CancellationToken deadline) where T : class
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline);
        var waitToken = linked.Token;

        while (true)
        {
            var claim = await _claims.TryAcquireAsync(kind, reference, _time.GetUtcNow() + Lease, waitToken);
            if (claim is not null)
            {
                return await WriteAsync(claim, find, create, deadline);
            }

            var holder = await _claims.FindAsync(kind, reference, waitToken);
            if (holder is null)
            {
                continue; // Released since our attempt.
            }

            if (holder.Status == BillingClaimStatus.Completed)
            {
                var existing = await find(waitToken);
                if (existing is not null)
                {
                    return new GuardedWrite<T>(existing, false);
                }
                if (!holder.IsExpired(_time.GetUtcNow()))
                {
                    return GuardedWrite<T>.Pending; // Created moments ago and not visible yet.
                }
                await _claims.TryReleaseAsync(holder, waitToken); // Purged at the provider since.
                continue;
            }

            if (holder.IsExpired(_time.GetUtcNow()))
            {
                await SettleAsync(holder, find, waitToken);
                continue;
            }

            if (holder.Status == BillingClaimStatus.Unknown)
            {
                return GuardedWrite<T>.Pending;
            }

            try
            {
                await Task.Delay(PollInterval, _time, waitToken);
            }
            catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
            {
                return GuardedWrite<T>.Pending; // The other request outlasted our budget.
            }
        }
    }

    /// <summary>Settles claims whose owner crashed or could not establish the outcome.</summary>
    public async Task SettleAbandonedAsync(CancellationToken cancellationToken)
    {
        foreach (var claim in await _claims.ListAbandonedAsync(_time.GetUtcNow(), 100, cancellationToken))
        {
            try
            {
                if (claim.Kind == BillingClaimKind.Customer)
                {
                    await SettleAsync(claim, ct => _gateway.FindCustomerAsync(claim.Reference, ct), cancellationToken);
                }
                else
                {
                    await SettleAsync(claim, ct => _gateway.FindSubscriptionAsync(claim.Reference, ct), cancellationToken);
                }
            }
            catch (BillingProviderException ex)
            {
                _logger.LogWarning("Billing claim {ClaimId} could not be settled ({Failure}); it stays for the next pass.",
                    claim.Id, ex.Failure);
            }
        }
    }

    private async Task<GuardedWrite<T>> WriteAsync<T>(BillingClaim claim, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create, CancellationToken deadline) where T : class
    {
        T? existing;
        try
        {
            // An earlier write for this reference may have landed after its claim was given up.
            existing = await find(deadline);
        }
        catch
        {
            await TryRecordAsync(claim, ct => _claims.TryReleaseAsync(claim, ct)); // Nothing was sent.
            throw;
        }

        if (existing is not null)
        {
            await CompleteAsync(claim);
            return new GuardedWrite<T>(existing, false);
        }

        T created;
        try
        {
            created = await create(deadline);
        }
        catch (BillingProviderException ex) when (ex.Failure is BillingFailure.Unavailable or BillingFailure.Misconfigured)
        {
            await TryRecordAsync(claim, ct => _claims.TryReleaseAsync(claim, ct)); // Refused before anything happened.
            throw;
        }
        catch (BillingProviderException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            // The refusal may be "this reference is taken", in which case the record we want is already there.
            if (await TryFindAsync(claim, find) is { } taken)
            {
                await CompleteAsync(claim);
                return new GuardedWrite<T>(taken, false);
            }
            await TryRecordAsync(claim, ct => _claims.TryReleaseAsync(claim, ct));
            throw;
        }
        catch (Exception ex)
        {
            // The write may have taken effect. Ask the provider; if it cannot tell us yet, the sweep will settle it.
            if (await TryFindAsync(claim, find) is { } landed)
            {
                _logger.LogInformation("Billing claim {ClaimId} settled: the write had taken effect.", claim.Id);
                await CompleteAsync(claim);
                return new GuardedWrite<T>(landed, true);
            }

            _logger.LogWarning("Outcome of billing claim {ClaimId} is unknown ({ExceptionType}).", claim.Id, ex.GetType().Name);
            await TryRecordAsync(claim, ct =>
                _claims.TryUpdateAsync(claim, BillingClaimStatus.Unknown, _time.GetUtcNow() + UnknownGrace, ct));
            return GuardedWrite<T>.Pending;
        }

        _logger.LogInformation("Billing claim {ClaimId} completed.", claim.Id);
        await CompleteAsync(claim);
        return new GuardedWrite<T>(created, true);
    }

    private async Task SettleAsync<T>(BillingClaim claim, Func<CancellationToken, Task<T?>> find,
        CancellationToken cancellationToken) where T : class
    {
        var found = await find(cancellationToken);
        var settled = found is not null
            ? await _claims.TryUpdateAsync(claim, BillingClaimStatus.Completed, _time.GetUtcNow() + Lease, cancellationToken)
            : await _claims.TryReleaseAsync(claim, cancellationToken);

        if (settled)
        {
            _logger.LogInformation("Abandoned billing claim {ClaimId} settled; record exists: {Exists}.", claim.Id, found is not null);
        }
    }

    private async Task<T?> TryFindAsync<T>(BillingClaim claim, Func<CancellationToken, Task<T?>> find) where T : class
    {
        // Its own budget: the operation's deadline may be the very reason the write failed.
        using var settlement = new CancellationTokenSource(SettlementBudget, _time);
        try
        {
            return await find(settlement.Token);
        }
        catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
        {
            _logger.LogWarning("Billing claim {ClaimId} could not be looked up ({ExceptionType}).", claim.Id, ex.GetType().Name);
            return null;
        }
    }

    private Task CompleteAsync(BillingClaim claim) => TryRecordAsync(claim, ct =>
        _claims.TryUpdateAsync(claim, BillingClaimStatus.Completed, _time.GetUtcNow() + Lease, ct));

    /// <summary>
    /// The provider has already answered, so failing to note that down must not change what the caller is told.
    /// The claim simply expires and is settled from the provider's records.
    /// </summary>
    private async Task TryRecordAsync(BillingClaim claim, Func<CancellationToken, Task<bool>> record)
    {
        using var settlement = new CancellationTokenSource(SettlementBudget, _time);
        try
        {
            await record(settlement.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Billing claim {ClaimId} could not be updated ({ExceptionType}); it will expire.",
                claim.Id, ex.GetType().Name);
        }
    }
}
