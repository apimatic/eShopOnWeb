using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    // The billing system requires a last name; eShopOnWeb accounts do not record one.
    public const string FallbackLastName = "Shopper";

    private readonly IBillingGateway _billingGateway;
    private readonly KeyedAsyncLock _subscriberLocks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway,
        KeyedAsyncLock subscriberLocks,
        IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _subscriberLocks = subscriberLocks;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return _billingGateway.ListPlansAsync(cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string? planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(subscriber.UserName, nameof(subscriber.UserName));

        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = ResolvePlan(plans, planHandle);
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingValidationException(
                $"Plan '{plan.Handle}' requires a payment method, which cannot be collected through this API.");
        }

        var customerReference = BillingReferences.ForCustomer(subscriber.UserName);

        // Requests of one shopper are handled one at a time in this process, so the usual
        // double-click resolves to "create, then find it already there". Requests racing on
        // different instances are settled by the billing system's unique references below.
        using (await _subscriberLocks.AcquireAsync(customerReference, cancellationToken))
        {
            var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);
            var subscriptions = await _billingGateway.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

            var current = subscriptions
                .Where(s => IsForPlan(s, plan) && !SubscriptionStates.IsEnded(s.State))
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefault();
            if (current is not null)
            {
                _logger.LogInformation("Subscription {SubscriptionId} to plan {PlanHandle} already exists for billing customer {CustomerId}; returning it.",
                    current.Id, plan.Handle, customer.Id);
                return new SubscribeResult(current, Created: false);
            }

            // Every earlier subscription to this plan has ended and keeps its reference
            // forever, so the new one takes the next generation. Concurrent requests read the
            // same history and therefore compete for the same reference.
            var generation = 1 + subscriptions
                .Select(s => BillingReferences.GenerationOf(s.Reference, customerReference, plan.Handle) ?? 0)
                .DefaultIfEmpty(0)
                .Max();
            var subscriptionReference = BillingReferences.ForSubscription(customerReference, plan.Handle, generation);

            try
            {
                var created = await _billingGateway.CreateSubscriptionAsync(
                    new NewBillingSubscription(customer.Id, plan.Handle, subscriptionReference), cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} ({State}) to plan {PlanHandle} for billing customer {CustomerId}.",
                    created.Id, created.State, plan.Handle, customer.Id);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingValidationException)
            {
                // Either a genuine rejection, or another instance created the subscription
                // between our read and our write and now owns the reference.
                var winner = await _billingGateway.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (winner is not null && !SubscriptionStates.IsEnded(winner.State))
                {
                    _logger.LogInformation("Subscription {SubscriptionId} to plan {PlanHandle} was created concurrently for billing customer {CustomerId}; returning it.",
                        winner.Id, plan.Handle, customer.Id);
                    return new SubscribeResult(winner, Created: false);
                }

                throw;
            }
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customer = await _billingGateway.FindCustomerByReferenceAsync(BillingReferences.ForCustomer(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _billingGateway.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    private static SubscriptionPlan ResolvePlan(IReadOnlyList<SubscriptionPlan> plans, string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            var fallback = plans.FirstOrDefault(p => p.IsDefault) ?? (plans.Count == 1 ? plans[0] : null);
            return fallback ?? throw new BillingValidationException(
                $"A planHandle is required. Available plans: {DescribeHandles(plans)}.");
        }

        var requested = planHandle.Trim();
        return plans.FirstOrDefault(p => string.Equals(p.Handle, requested, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(
                $"Plan '{requested}' is not available. Available plans: {DescribeHandles(plans)}.");
    }

    private static string DescribeHandles(IReadOnlyList<SubscriptionPlan> plans)
    {
        return plans.Count == 0 ? "none" : string.Join(", ", plans.Select(p => p.Handle));
    }

    private static bool IsForPlan(BillingSubscription subscription, SubscriptionPlan plan)
    {
        return string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, string customerReference, CancellationToken cancellationToken)
    {
        var customer = await _billingGateway.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        if (string.IsNullOrWhiteSpace(subscriber.Email))
        {
            throw new BillingValidationException("An email address is required to subscribe.");
        }

        var email = subscriber.Email.Trim();
        var newCustomer = new NewBillingCustomer(
            customerReference,
            email,
            FirstNonBlank(subscriber.FirstName, LocalPart(email)),
            FirstNonBlank(subscriber.LastName, FallbackLastName));

        try
        {
            customer = await _billingGateway.CreateCustomerAsync(newCustomer, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId} for reference {CustomerReference}.", customer.Id, customerReference);
            return customer;
        }
        catch (BillingValidationException)
        {
            // Either a genuine rejection, or another instance created the customer between
            // our lookup and our create and now owns the reference.
            customer = await _billingGateway.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private static string FirstNonBlank(string? preferred, string fallback)
    {
        return string.IsNullOrWhiteSpace(preferred) ? fallback : preferred.Trim();
    }

    private static string LocalPart(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 ? email[..at] : email;
    }
}
