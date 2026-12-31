using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Recurring-subscription use cases. The billing system is the only store of customers and
/// subscriptions; nothing is mirrored locally.
/// </summary>
/// <remarks>
/// A shopper holds at most one live subscription per plan. Repeated or concurrent subscribe requests
/// are made safe by (1) serialising them per user within this process, (2) returning an existing live
/// subscription instead of creating another, and (3) giving each new subscription a predictable
/// reference, so that the billing system rejects a duplicate created by another process.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const string CustomerLastName = "eShopOnWeb";

    private readonly IBillingGateway _billing;
    private readonly KeyedAsyncLock _subscriberLock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        KeyedAsyncLock subscriberLock,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscriberLock = subscriberLock;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        // Checked first so that an unknown plan has no side effects. It also limits shoppers to the
        // configured product family rather than any product on the billing site.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        // Maxio would accept an invoice-billed signup to such a plan, silently overriding the
        // merchant's requirement, so it has to be refused here.
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        using var subscriberLock = await _subscriberLock.AcquireAsync(subscriber.BillingReference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        var reference = NextReference(subscriber.BillingReference, plan.Handle, subscriptions);
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, cancellationToken);
            _logger.LogInformation("Created subscription {0} to plan {1} for billing customer {2}.",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (DuplicateBillingReferenceException)
        {
            // Another process got there first.
            var winner = FindLive(await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken), plan.Handle)
                ?? throw new DuplicateException("A subscription request for this plan is already being processed. Try again shortly.");
            return new SubscribeResult(winner, Created: false);
        }
        catch (BillingUnavailableException)
        {
            // A timeout or dropped connection does not mean the signup failed.
            var recovered = await TryFindByReferenceAsync(customer.Id, reference, cancellationToken);
            if (recovered is null) throw;

            _logger.LogWarning("Subscription {0} was created although the signup call failed.", recovered.Id);
            return new SubscribeResult(recovered, Created: true);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.BillingReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = subscriber.BillingReference;
        var customer = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null) return customer;

        // eShopOnWeb keeps no personal name, so derive a recognisable one from the email address.
        var firstName = subscriber.Email.Split('@')[0];
        var newCustomer = new NewBillingCustomer(reference, subscriber.Email,
            string.IsNullOrWhiteSpace(firstName) ? subscriber.UserName : firstName, CustomerLastName);
        try
        {
            return await _billing.CreateCustomerAsync(newCustomer, cancellationToken);
        }
        catch (DuplicateBillingReferenceException)
        {
            // References are unique in the billing system, so a concurrent request created it.
            return await _billing.FindCustomerAsync(reference, cancellationToken)
                ?? throw new DuplicateException("A subscription request is already being processed. Try again shortly.");
        }
    }

    private async Task<CustomerSubscription?> TryFindByReferenceAsync(long customerId, string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
            return subscriptions.FirstOrDefault(s => string.Equals(s.Reference, reference, StringComparison.OrdinalIgnoreCase));
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not check whether subscription {0} was created: {1}", reference, ex.Message);
            return null;
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => !s.HasEnded
            && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    // "<user>:<plan>" for the first signup, then "<user>:<plan>:2" and so on after a cancellation,
    // because an ended subscription keeps its reference.
    private static string NextReference(string customerReference, string planHandle,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var used = subscriptions
            .Select(s => s.Reference)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var baseReference = $"{customerReference}:{planHandle}";
        var reference = baseReference;
        for (var sequence = 2; used.Contains(reference); sequence++)
        {
            reference = $"{baseReference}:{sequence}";
        }
        return reference;
    }
}
