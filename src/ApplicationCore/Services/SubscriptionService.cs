using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribes shoppers to plans. The billing system is the record of who holds what; the claim
/// store only stops two requests from making the same billing write. Every write follows the same
/// order: claim, call the billing system, record the result.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-user:";
    private const string SubscriptionReferencePrefix = "eshop-sub:";
    private const string CustomerLastName = "eShopOnWeb";

    // Total time one request may spend on billing calls, and the extra time allowed to find out
    // what happened to a write whose response was lost.
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);

    private readonly ISubscriptionBillingGateway _billing;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billing,
        ISubscriptionClaimStore claims,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _claims = claims;
        _logger = logger;
    }

    /// <summary>
    /// The billing reference of a shopper. Built from the user name (the buyer id used across
    /// eShopOnWeb), which survives a re-seeded identity database; the identity id does not.
    /// </summary>
    public static string CustomerReference(string userName) => CustomerReferencePrefix + userName.ToLowerInvariant();

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        ReadAsync(_billing.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<CustomerSubscription>>(async token =>
        {
            var customerId = await _billing.FindCustomerIdAsync(CustomerReference(userName), token);

            return customerId is null
                ? Array.Empty<CustomerSubscription>()
                : await _billing.ListSubscriptionsAsync(customerId.Value, token);
        }, cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        // Writes use only the budget: a caller who disconnects must not abandon a write half way.
        // Reads also stop when the caller goes away.
        using var budget = new CancellationTokenSource(RequestBudget);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, cancellationToken);

        try
        {
            var catalog = await _billing.ListPlansAsync(reading.Token);
            var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                ?? throw new UnknownPlanException(planHandle);

            var customerId = await EnsureCustomerAsync(subscriber, reading.Token, budget.Token);

            return await EnsureSubscriptionAsync(customerId, CustomerReference(subscriber.UserName), plan.Handle,
                reading.Token, budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(ex);
        }
    }

    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CancellationToken reading, CancellationToken writing)
    {
        var reference = CustomerReference(subscriber.UserName);
        var customerId = await _billing.FindCustomerIdAsync(reference, reading);
        if (customerId is not null) return customerId.Value;

        var claim = new SubscriptionClaim($"customer:{reference}", reference);
        if (!await _claims.TryAddAsync(claim, writing))
        {
            var existing = await _claims.FindAsync(claim.Key, writing);
            if (existing is null || existing.IsInProgress) throw new SubscriptionInProgressException();

            // An earlier attempt ended without an answer and there is still no customer.
            if (existing.IsRecent) throw StillUnknown();

            existing.Restart(reference);
            if (!await _claims.TryUpdateAsync(existing, writing)) throw new SubscriptionInProgressException();
            claim = existing;
        }

        try
        {
            // Another request may have finished between the first read and the claim.
            customerId = await _billing.FindCustomerIdAsync(reference, reading)
                ?? await CreateCustomerAsync(subscriber, reference, writing);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
        {
            await MarkUnknownAsync(claim);
            throw;
        }
        catch
        {
            await ReleaseAsync(claim);
            throw;
        }

        await ReleaseAsync(claim);
        return customerId.Value;
    }

    private async Task<int> CreateCustomerAsync(Subscriber subscriber, string reference, CancellationToken writing)
    {
        var atSign = subscriber.Email.IndexOf('@');
        var firstName = atSign > 0 ? subscriber.Email[..atSign] : subscriber.UserName;

        try
        {
            var id = await _billing.CreateCustomerAsync(
                new BillingCustomerDetails(reference, firstName, CustomerLastName, subscriber.Email), writing);
            _logger.LogInformation("Created billing customer {CustomerId}", id);
            return id;
        }
        catch (BillingException ex) when (ex.Failure != BillingFailure.Unavailable)
        {
            // The reference is unique at the billing system, so a rejection can mean another
            // instance created this customer first, and a lost response can mean we did.
            var existing = await SettleAsync<int?>(token => _billing.FindCustomerIdAsync(reference, token));
            if (existing is not null) return existing.Value;
            throw;
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(int customerId, string customerReference,
        string planHandle, CancellationToken reading, CancellationToken writing)
    {
        var claim = new SubscriptionClaim($"subscription:{customerReference}:{planHandle}", NewSubscriptionReference());
        if (!await _claims.TryAddAsync(claim, writing))
        {
            var existing = await _claims.FindAsync(claim.Key, writing);
            if (existing is null || existing.IsInProgress) throw new SubscriptionInProgressException();

            var held = await FindLiveAsync(customerId, planHandle, existing.ProviderReference, reading);
            if (held is not null)
            {
                await CompleteAsync(existing, held);
                return new SubscribeResult(held, Created: false);
            }

            // A lost write may still arrive; only retry once it has had time to show up.
            if (existing.State != SubscriptionClaimState.Completed && existing.IsRecent) throw StillUnknown();

            existing.Restart(NewSubscriptionReference());
            if (!await _claims.TryUpdateAsync(existing, writing)) throw new SubscriptionInProgressException();
            claim = existing;
        }

        return await CreateSubscriptionAsync(claim, customerId, planHandle, reading, writing);
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(SubscriptionClaim claim, int customerId,
        string planHandle, CancellationToken reading, CancellationToken writing)
    {
        CustomerSubscription? held;
        try
        {
            // The billing system may know a subscription the claim store does not (restart, other channel).
            var subscriptions = await _billing.ListSubscriptionsAsync(customerId, reading);
            held = subscriptions.FirstOrDefault(s => s.IsLiveFor(planHandle));
        }
        catch
        {
            await ReleaseAsync(claim);
            throw;
        }

        if (held is not null)
        {
            await CompleteAsync(claim, held);
            return new SubscribeResult(held, Created: false);
        }

        CustomerSubscription created;
        try
        {
            created = await _billing.CreateSubscriptionAsync(customerId, planHandle, claim.ProviderReference, writing);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
        {
            var found = await SettleAsync<CustomerSubscription>(async token =>
                await _billing.FindSubscriptionAsync(claim.ProviderReference, token)
                ?? (await _billing.ListSubscriptionsAsync(customerId, token)).FirstOrDefault(s => s.IsLiveFor(planHandle)));

            if (found is null)
            {
                _logger.LogWarning("Outcome of subscribing billing customer {CustomerId} is unknown", customerId);
                await MarkUnknownAsync(claim);
                throw;
            }

            created = found;
        }
        catch (BillingException)
        {
            await ReleaseAsync(claim);
            throw;
        }

        await CompleteAsync(claim, created);
        _logger.LogInformation("Billing customer {CustomerId} subscribed: subscription {SubscriptionId}",
            customerId, created.Id);
        return new SubscribeResult(created, Created: true);
    }

    private async Task<CustomerSubscription?> FindLiveAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
        var live = subscriptions.FirstOrDefault(s => s.IsLiveFor(planHandle));
        if (live is not null) return live;

        var byReference = await _billing.FindSubscriptionAsync(reference, cancellationToken);
        return byReference is not null && byReference.IsLiveFor(planHandle) ? byReference : null;
    }

    /// <summary>Re-reads the billing system after a write. Returns default when that fails too.</summary>
    private async Task<T?> SettleAsync<T>(Func<CancellationToken, Task<T?>> read)
    {
        using var timeout = new CancellationTokenSource(SettleBudget);
        try
        {
            return await read(timeout.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning("Could not re-read the billing system after a write: {Reason}", ex.Message);
            return default;
        }
    }

    private static async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reading.CancelAfter(RequestBudget);
        try
        {
            return await read(reading.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(ex);
        }
    }

    // The three claim updates below run after the billing outcome is decided. A store failure here
    // must not replace that outcome; a claim left behind is re-checked against the billing system.

    private async Task CompleteAsync(SubscriptionClaim claim, CustomerSubscription subscription)
    {
        claim.Complete(subscription.Id);
        await TrySaveAsync(() => _claims.TryUpdateAsync(claim, CancellationToken.None));
    }

    private async Task MarkUnknownAsync(SubscriptionClaim claim)
    {
        claim.MarkUnknown();
        await TrySaveAsync(() => _claims.TryUpdateAsync(claim, CancellationToken.None));
    }

    private Task ReleaseAsync(SubscriptionClaim claim) =>
        TrySaveAsync(() => _claims.ReleaseAsync(claim, CancellationToken.None));

    private async Task TrySaveAsync(Func<Task> save)
    {
        try
        {
            await save();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not update a subscription claim: {Reason}", ex.Message);
        }
    }

    private static string NewSubscriptionReference() => SubscriptionReferencePrefix + Guid.NewGuid().ToString("N");

    private static BillingException TimedOut(Exception inner) =>
        new(BillingFailure.Unavailable, "The billing system did not respond in time. Please try again.", inner);

    private static BillingException StillUnknown() =>
        new(BillingFailure.OutcomeUnknown,
            "An earlier request is still being confirmed by the billing system. Check your subscriptions before trying again.");
}
