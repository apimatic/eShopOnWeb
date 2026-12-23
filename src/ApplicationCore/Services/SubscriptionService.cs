using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    private const string CustomerLastName = "eShopOnWeb";
    private const int MaxReferenceAttempts = 3;

    // Serializes subscribe requests per shopper within this process, so a double-click waits for the
    // first request and then finds its result. Across instances, unique references do the same job.
    private static readonly SemaphoreSlim[] ShopperLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billing;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                   ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var customerReference = SubscriptionReferences.ForCustomer(subscriber.UserName);
        var shopperLock = ShopperLocks[(uint)customerReference.GetHashCode() % ShopperLocks.Length];

        await shopperLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);
            var existing = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

            var current = existing.FirstOrDefault(s => !s.IsEnded && IsForPlan(s, plan));
            if (current is not null)
            {
                return new SubscribeResult(current, Created: false);
            }

            var sequence = SubscriptionReferences.NextSequence(existing, customerReference, plan.Handle);
            return await CreateSubscriptionAsync(customer, plan, customerReference, sequence);
        }
        finally
        {
            shopperLock.Release();
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        // Browsing an account must not create billing records.
        var customer = await _billing.FindCustomerAsync(
            SubscriptionReferences.ForCustomer(subscriber.UserName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .Where(s => s.InCatalog)
            .OrderBy(s => s.IsEnded)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference,
        CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var firstName = subscriber.UserName.Split('@')[0];
        var newCustomer = new NewBillingCustomer(reference,
            string.IsNullOrWhiteSpace(firstName) ? subscriber.UserName : firstName,
            CustomerLastName,
            subscriber.Email);

        try
        {
            // Writes are not tied to the caller's token: abandoning one half-way leaves its outcome unknown.
            return await _billing.CreateCustomerAsync(newCustomer, CancellationToken.None);
        }
        catch (BillingException ex) when (MayAlreadyExist(ex))
        {
            // References are unique, so another request may have created this customer first.
            return await _billing.FindCustomerAsync(reference, CancellationToken.None)
                   ?? Rethrow<BillingCustomer>(ex);
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        string customerReference, int firstSequence)
    {
        for (var sequence = firstSequence; sequence < firstSequence + MaxReferenceAttempts; sequence++)
        {
            var reference = SubscriptionReferences.ForSubscription(customerReference, plan.Handle, sequence);
            try
            {
                var created = await _billing.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, plan.Handle, reference), CancellationToken.None);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}",
                    created.Id, plan.Handle, customer.Id);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (MayAlreadyExist(ex))
            {
                var holder = await _billing.FindSubscriptionAsync(reference, CancellationToken.None)
                             ?? Rethrow<CustomerSubscription>(ex);

                if (holder.CustomerId == customer.Id && !holder.IsEnded && IsForPlan(holder, plan))
                {
                    // A lost response means this request created it; a rejection means another one did.
                    return new SubscribeResult(holder, Created: ex is BillingUnavailableException);
                }

                // Only an ended subscription makes it safe to take the next reference.
                if (!holder.IsEnded)
                {
                    break;
                }
            }
        }

        throw new SubscriptionConflictException();
    }

    private static bool IsForPlan(CustomerSubscription subscription, SubscriptionPlan plan) =>
        string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);

    private static bool MayAlreadyExist(BillingException exception) =>
        exception is BillingRejectedException or BillingUnavailableException { OutcomeUnknown: true };

    private static T Rethrow<T>(Exception exception)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
        throw exception;
    }
}
