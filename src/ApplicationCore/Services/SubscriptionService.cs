using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    private const string PlaceholderLastName = "Shopper";
    private const string SubscriptionKeyPrefix = "subscription:";

    private readonly IBillingGateway _billing;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IShopperDirectory _shoppers;
    private readonly SubscriptionTimings _timings;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        ISubscriptionClaimStore claims,
        IShopperDirectory shoppers,
        SubscriptionTimings timings,
        TimeProvider clock,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _claims = claims;
        _shoppers = shoppers;
        _timings = timings;
        _clock = clock;
        _logger = logger;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(_billing.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync<IReadOnlyList<CustomerSubscription>>(async token =>
        {
            var shopper = await RequireShopperAsync(userName);

            // A read never creates a customer: no billing customer simply means no subscriptions.
            var customer = await _billing.FindCustomerAsync(shopper.CustomerReference, token);
            return customer is null
                ? Array.Empty<CustomerSubscription>()
                : await _billing.ListSubscriptionsAsync(customer.Id, token);
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync(async token =>
        {
            var shopper = await RequireShopperAsync(userName);

            // Only plans this store offers may be subscribed to; checked before anything is written.
            var catalog = await _billing.ListPlansAsync(token);
            var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
                ?? throw new BillingException(BillingFailure.UnknownPlan, "The requested plan is not available.");

            var customer = await EnsureCustomerAsync(shopper, token);

            var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, token);
            var forPlan = subscriptions.Where(s => s.PlanHandle == plan.Handle).ToList();
            var current = forPlan.FirstOrDefault(s => !s.IsEnded);
            if (current is not null)
            {
                return new SubscribeResult(current, Created: false);
            }

            // Counting ended subscriptions gives a later re-subscribe a new key, while concurrent
            // requests for the same subscription compute the same one.
            var key = $"{SubscriptionKeyPrefix}{shopper.CustomerReference}:{plan.Handle}:{forPlan.Count}";

            var (subscription, created) = await ExecuteOnceAsync(
                key,
                providerReference: $"eshop-{Guid.NewGuid():N}",
                create: (reference, t) => _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, t),
                find: (reference, t) => FindSubscriptionAsync(customer.Id, plan.Handle, reference, t),
                providerId: s => s.Id,
                token);

            _logger.LogInformation("Subscribe {Outcome}: customer {CustomerId}, subscription {SubscriptionId}, plan {Plan}, state {State}",
                created ? "created" : "already existed", customer.Id, subscription.Id, plan.Handle, subscription.State ?? "unknown");

            return new SubscribeResult(subscription, created);
        }, cancellationToken);

    private async Task<BillingCustomer> EnsureCustomerAsync(Shopper shopper, CancellationToken cancellationToken)
    {
        var reference = shopper.CustomerReference;
        var existing = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (customer, _) = await ExecuteOnceAsync(
            $"customer:{reference}",
            providerReference: reference,
            create: (_, t) => _billing.CreateCustomerAsync(NewCustomerFor(shopper), t),
            find: _billing.FindCustomerAsync,
            providerId: c => c.Id,
            cancellationToken);
        return customer;
    }

    private static NewBillingCustomer NewCustomerFor(Shopper shopper)
    {
        // eShopOnWeb users have no name on record, so one is derived from the address.
        var email = string.IsNullOrWhiteSpace(shopper.Email) ? shopper.UserName : shopper.Email;
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : email;
        return new NewBillingCustomer(shopper.CustomerReference, email, firstName, PlaceholderLastName);
    }

    private async Task<CustomerSubscription?> FindSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken)
    {
        var byReference = await _billing.FindSubscriptionAsync(reference, cancellationToken);
        if (byReference is not null)
        {
            return byReference;
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s => s.Reference == reference)
            ?? subscriptions.FirstOrDefault(s => s.PlanHandle == planHandle && !s.IsEnded);
    }

    /// <summary>
    /// Performs a provider write at most once per key: claim, call the provider, record the result.
    /// </summary>
    private async Task<(T Value, bool Created)> ExecuteOnceAsync<T>(string key,
        string providerReference,
        Func<string, CancellationToken, Task<T>> create,
        Func<string, CancellationToken, Task<T?>> find,
        Func<T, int> providerId,
        CancellationToken cancellationToken) where T : class
    {
        var giveUpAt = _clock.GetUtcNow() + _timings.InFlightWait;
        var released = false;

        while (true)
        {
            var claim = new SubscriptionClaim(key, providerReference, _clock.GetUtcNow());
            if (await _claims.TryAddAsync(claim, cancellationToken))
            {
                return await CreateUnderClaimAsync(claim, create, find, providerId);
            }

            var held = await _claims.FindAsync(key, cancellationToken);
            var stale = held is not null && _clock.GetUtcNow() - held.UpdatedAt > _timings.StaleClaimAfter;

            if (held is null || (held.State == SubscriptionClaimState.Pending && !stale))
            {
                // Another request holds the claim (a double click, typically): wait for its result.
                if (_clock.GetUtcNow() >= giveUpAt)
                {
                    throw InProgress();
                }

                await Task.Delay(_timings.InFlightPollInterval, cancellationToken);
                continue;
            }

            var found = await find(held.ProviderReference, cancellationToken);
            if (found is not null)
            {
                if (held.State != SubscriptionClaimState.Completed)
                {
                    await CompleteAsync(held, providerId(found));
                }

                return (found, false);
            }

            // The provider may still be processing a recent request whose outcome is unknown.
            if (held.State == SubscriptionClaimState.Unknown && !stale)
            {
                throw OutcomeUnknown();
            }

            if (released)
            {
                throw InProgress();
            }

            released = true;
            await _claims.TryRemoveAsync(held, cancellationToken);
        }
    }

    private async Task<(T Value, bool Created)> CreateUnderClaimAsync<T>(SubscriptionClaim claim,
        Func<string, CancellationToken, Task<T>> create,
        Func<string, CancellationToken, Task<T?>> find,
        Func<T, int> providerId) where T : class
    {
        T value;
        try
        {
            // Not tied to the caller's cancellation: once claimed, the write is seen through.
            using var writeBudget = new CancellationTokenSource(_timings.RequestBudget, _clock);
            value = await create(claim.ProviderReference, writeBudget.Token);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            // A refusal can mean somebody else already created it.
            var existing = await TryFindAsync(find, claim.ProviderReference);
            if (existing is not null)
            {
                await CompleteAsync(claim, providerId(existing));
                return (existing, false);
            }

            await ReleaseAsync(claim);
            throw;
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
        {
            var settled = await TryFindAsync(find, claim.ProviderReference);
            if (settled is not null)
            {
                await CompleteAsync(claim, providerId(settled));
                return (settled, true);
            }

            var expected = claim.Version;
            claim.MarkUnknown(_clock.GetUtcNow());
            await RecordAsync(() => _claims.TryUpdateAsync(claim, expected, CancellationToken.None), claim);
            _logger.LogWarning("Billing write has an unknown outcome: {Claim}", Describe(claim));
            throw OutcomeUnknown(ex);
        }
        catch (BillingException)
        {
            await ReleaseAsync(claim);
            throw;
        }

        await CompleteAsync(claim, providerId(value));
        return (value, true);
    }

    private async Task<T?> TryFindAsync<T>(Func<string, CancellationToken, Task<T?>> find, string reference)
        where T : class
    {
        using var settlement = new CancellationTokenSource(_timings.SettlementBudget, _clock);
        try
        {
            return await find(reference, settlement.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning("Could not re-read the billing provider after a write: {Error}", ex.Message);
            return null;
        }
    }

    private Task CompleteAsync(SubscriptionClaim claim, int id)
    {
        var expected = claim.Version;
        claim.Complete(id, _clock.GetUtcNow());
        return RecordAsync(() => _claims.TryUpdateAsync(claim, expected, CancellationToken.None), claim);
    }

    private Task ReleaseAsync(SubscriptionClaim claim) =>
        RecordAsync(() => _claims.TryRemoveAsync(claim, CancellationToken.None), claim);

    // Failing to record locally must not hide what happened at the provider. A claim left behind
    // is settled against the provider once it is stale.
    private async Task RecordAsync(Func<Task<bool>> save, SubscriptionClaim claim)
    {
        try
        {
            await save();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not update billing claim {Claim}: {Error}", Describe(claim), ex.GetType().Name);
        }
    }

    // Claim keys and customer references contain the shopper's address, which stays out of the logs.
    private static string Describe(SubscriptionClaim claim) =>
        claim.Key.StartsWith(SubscriptionKeyPrefix, StringComparison.Ordinal)
            ? $"subscription with reference {claim.ProviderReference}"
            : "customer creation";

    private async Task<Shopper> RequireShopperAsync(string userName) =>
        await _shoppers.FindByUserNameAsync(userName)
            ?? throw new BillingException(BillingFailure.UnknownShopper, "The signed-in user no longer exists.");

    private async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource(_timings.RequestBudget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            return await operation(linked.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.TimedOut, "The billing provider did not answer in time.", ex);
        }
    }

    private static BillingException InProgress() =>
        new(BillingFailure.InProgress, "This subscription request is already being processed.");

    private static BillingException OutcomeUnknown(Exception? inner = null) =>
        new(BillingFailure.OutcomeUnknown,
            "The request was sent but is not confirmed yet. Check your subscriptions before trying again.", inner);
}
