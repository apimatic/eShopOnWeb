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
    private const int DUPLICATE_LOOKUP_ATTEMPTS = 4;

    private readonly IBillingGateway _billing;
    private readonly SubscriptionRequestCoordinator _coordinator;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        SubscriptionRequestCoordinator coordinator,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _coordinator = coordinator;
        _logger = logger;
    }

    /// <summary>Pause between checks for a subscription created by a concurrent request.</summary>
    public TimeSpan DuplicateLookupDelay { get; init; } = TimeSpan.FromSeconds(1);

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.CustomerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(BillingErrorKind.PlanNotFound, $"No subscription plan '{planHandle}' is available.");

        using var _ = await _coordinator.LockAsync(subscriber.CustomerReference, cancellationToken);

        var customer = await _billing.FindCustomerAsync(subscriber.CustomerReference, cancellationToken);
        IReadOnlyList<CustomerSubscription> subscriptions = Array.Empty<CustomerSubscription>();
        if (customer is not null)
        {
            subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = FindCurrent(subscriptions, plan.Handle);
            if (existing is not null)
            {
                return new SubscribeResult(existing, Created: false);
            }
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingErrorKind.PaymentMethodRequired,
                $"Plan '{plan.Handle}' requires a payment method, which is not supported yet.");
        }

        customer ??= await EnsureCustomerAsync(subscriber, cancellationToken);

        // The newest previous subscription is part of the key, so subscribing again after a
        // cancellation is a new operation.
        var previousId = subscriptions.Where(s => SamePlan(s, plan.Handle)).Select(s => s.Id).DefaultIfEmpty().Max();
        var operationKey = $"subscribe|{customer.Id}|{plan.Handle}|{previousId}";

        return await CreateSubscriptionAsync(customer, plan, operationKey);
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        string operationKey)
    {
        // From here on the caller going away must not abort the write half way.
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle,
                _coordinator.CreateToken(operationKey), CancellationToken.None);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex.Kind == BillingErrorKind.DuplicateSubmission)
        {
            _logger.LogWarning("Duplicate subscription request for customer {CustomerId}, plan {PlanHandle}.",
                customer.Id, plan.Handle);

            for (var attempt = 1; attempt <= DUPLICATE_LOOKUP_ATTEMPTS; attempt++)
            {
                var existing = await FindCurrentAsync(customer.Id, plan.Handle);
                if (existing is not null)
                {
                    return new SubscribeResult(existing, Created: false);
                }

                if (attempt < DUPLICATE_LOOKUP_ATTEMPTS)
                {
                    await Task.Delay(DuplicateLookupDelay);
                }
            }

            throw new BillingException(BillingErrorKind.InProgress,
                "This subscription request was already submitted. Check your subscriptions before trying again.", ex)
            {
                RetryAfter = TimeSpan.FromMinutes(2)
            };
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning("Outcome of subscription request for customer {CustomerId} is unknown; checking.",
                customer.Id);

            var existing = await FindCurrentAsync(customer.Id, plan.Handle);
            if (existing is null)
            {
                // Keep the same token: the original request may still be in flight.
                throw;
            }

            return new SubscribeResult(existing, Created: true);
        }
        catch (BillingException)
        {
            _coordinator.Renew(operationKey);
            throw;
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = subscriber.CustomerReference;
        var localPart = subscriber.Email.Split('@')[0];

        try
        {
            return await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, localPart, "eShopOnWeb", subscriber.Email), cancellationToken);
        }
        catch (BillingException ex) when (ex.Kind == BillingErrorKind.Rejected || ex.OutcomeUnknown)
        {
            // References are unique, so another request may have created the customer first.
            var customer = await _billing.FindCustomerAsync(reference, cancellationToken);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    private async Task<CustomerSubscription?> FindCurrentAsync(long customerId, string planHandle) =>
        FindCurrent(await _billing.ListSubscriptionsAsync(customerId, CancellationToken.None), planHandle);

    private static CustomerSubscription? FindCurrent(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.Where(s => SamePlan(s, planHandle) && !s.IsEnded).OrderByDescending(s => s.Id).FirstOrDefault();

    private static bool SamePlan(CustomerSubscription subscription, string planHandle) =>
        string.Equals(subscription.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);
}
