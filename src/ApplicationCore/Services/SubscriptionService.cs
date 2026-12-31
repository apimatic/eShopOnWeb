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

/// <summary>
/// The billing system is the only system of record; nothing is mirrored locally. Idempotency rests on
/// its unique customer and subscription references: concurrent requests, on any number of app
/// instances, derive the same reference, so it accepts exactly one of them and the others pick up
/// the winner's record.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxPendingPolls = 10;

    private readonly IBillingGateway _billingGateway;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway, IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _logger = logger;
    }

    /// <summary>How long to wait between checks on a signup that is still being processed.</summary>
    public TimeSpan PendingPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _billingGateway.FindCustomerAsync(subscriber.CustomerReference, cancellationToken);

        return customer is null
            ? Array.Empty<CustomerSubscription>()
            : await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // The billing site can hold products that this shop does not sell, so only accept listed plans.
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        if (plans.All(plan => plan.Handle != planHandle))
        {
            throw new PlanNotFoundException(planHandle);
        }

        var customer = await GetOrCreateCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = subscriptions.FirstOrDefault(s => s.PlanHandle == planHandle && !s.HasEnded);
        if (existing is not null)
        {
            return new SubscribeResult(await WaitWhilePendingAsync(existing, cancellationToken), Created: false);
        }

        return await CreateSubscriptionAsync(customer, planHandle, NextReference(customer, planHandle, subscriptions), cancellationToken);
    }

    private async Task<BillingCustomer> GetOrCreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billingGateway.FindCustomerAsync(subscriber.CustomerReference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            customer = await _billingGateway.CreateCustomerAsync(subscriber, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (BillingException)
        {
            // Either a concurrent request got there first, or our own request went through but the
            // response was lost. In both cases the customer now exists.
            customer = await _billingGateway.FindCustomerAsync(subscriber.CustomerReference, cancellationToken);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, string planHandle, string reference, CancellationToken cancellationToken)
    {
        try
        {
            var created = await _billingGateway.CreateSubscriptionAsync(customer.Id, planHandle, reference, cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} to {PlanHandle} for billing customer {CustomerId}",
                created.Id, planHandle, customer.Id);
            return new SubscribeResult(await WaitWhilePendingAsync(created, cancellationToken), Created: true);
        }
        catch (BillingException ex)
        {
            // As for customers: a concurrent request may have won, or our response may have been lost.
            var existing = await _billingGateway.FindSubscriptionAsync(reference, cancellationToken);
            if (existing is null || existing.HasEnded)
            {
                throw;
            }

            _logger.LogInformation("Subscription {SubscriptionId} already exists; recovered from: {Reason}", existing.Id, ex.Message);
            return new SubscribeResult(await WaitWhilePendingAsync(existing, cancellationToken), Created: false);
        }
    }

    /// <summary>
    /// The reference for the customer's next signup to a plan. Ended subscriptions keep their
    /// reference forever, so re-subscribing after a cancellation needs the next number.
    /// </summary>
    private static string NextReference(BillingCustomer customer, string planHandle, IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet();
        var sequence = 1;
        string reference;
        do
        {
            reference = $"eshop:{customer.Id}:{planHandle}:{sequence++}";
        } while (used.Contains(reference));

        return reference;
    }

    /// <summary>
    /// Another request's signup is visible as "pending" before its outcome is known. Wait for it to
    /// settle rather than confirming a subscription that may yet fail.
    /// </summary>
    private async Task<CustomerSubscription> WaitWhilePendingAsync(CustomerSubscription subscription, CancellationToken cancellationToken)
    {
        for (var poll = 0; subscription.IsPending && subscription.Reference is not null && poll < MaxPendingPolls; poll++)
        {
            await Task.Delay(PendingPollInterval, cancellationToken);

            subscription = await _billingGateway.FindSubscriptionAsync(subscription.Reference, cancellationToken)
                ?? throw new BillingRejectedException(new[] { "The subscription could not be completed." });
        }

        return subscription;
    }
}
