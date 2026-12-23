using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribes shoppers to recurring plans. The billing provider is the system of record: nothing is
/// stored locally, and a shopper is linked to their billing customer through the buyer id, which is
/// sent to the provider as the customer reference.
/// </summary>
/// <remarks>
/// Subscribing is idempotent at three levels:
/// <list type="number">
/// <item>requests for the same shopper are serialised in this process, so a double-click is handled
/// one after the other;</item>
/// <item>a shopper who already holds a subscription to the plan that has not ended gets it back;</item>
/// <item>customers and subscriptions are created with deterministic references that the provider
/// keeps unique, so a request racing on another instance - or one repeated after a timeout whose
/// outcome was unknown - cannot create a duplicate either.</item>
/// </list>
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    // Used as the customer's last name when all we know about the shopper is an e-mail address;
    // the billing provider requires both names.
    private const string PlaceholderLastName = "(eShopOnWeb)";

    private readonly ISubscriptionBillingGateway _billingGateway;
    private readonly ISubscriberDirectory _subscriberDirectory;
    private readonly KeyedAsyncLock _subscribeLocks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billingGateway,
        ISubscriberDirectory subscriberDirectory,
        KeyedAsyncLock subscribeLocks,
        IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _subscriberDirectory = subscriberDirectory;
        _subscribeLocks = subscribeLocks;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return _billingGateway.ListPlansAsync(cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        var subscriber = await GetSubscriberAsync(userName);

        // Only plans in the configured catalog can be bought, whatever else exists at the provider.
        var requestedHandle = planHandle.Trim();
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(requestedHandle);

        using (await _subscribeLocks.AcquireAsync(subscriber.BuyerId, cancellationToken))
        {
            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
            var subscriptions = await _billingGateway.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

            var current = FindCurrent(subscriptions, plan);
            if (current is not null)
            {
                _logger.LogInformation("Customer {CustomerId} is already subscribed to plan {PlanHandle} (subscription {SubscriptionId}); nothing created.",
                    customer.Id, plan.Handle, current.Id);
                return new SubscribeResult(current, Created: false);
            }

            var reference = NextSubscriptionReference(customer.Id, plan.Handle, subscriptions);
            try
            {
                var created = await _billingGateway.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, plan.Handle, reference), cancellationToken);

                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerId}.",
                    created.Id, plan.Handle, customer.Id);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingRequestRejectedException)
            {
                // The provider refuses a duplicate reference, so a rejection may mean a concurrent
                // request (on another instance) created this very subscription first. If so, that
                // subscription is the answer; any other rejection is passed on to the caller.
                var winner = await _billingGateway.FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (winner is null || winner.HasEnded || (winner.CustomerId is not null && winner.CustomerId != customer.Id))
                {
                    throw;
                }

                _logger.LogInformation("Subscription {SubscriptionId} to plan {PlanHandle} was created concurrently for customer {CustomerId}; returning it.",
                    winner.Id, plan.Handle, customer.Id);
                return new SubscribeResult(winner, Created: false);
            }
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        var customer = await _billingGateway.FindCustomerByReferenceAsync(subscriber.BuyerId, cancellationToken);
        if (customer is null)
        {
            // Never subscribed: there is no billing customer yet, and reading must not create one.
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .ToList();
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriberNotFoundException();
        }

        return await _subscriberDirectory.FindByUserNameAsync(userName) ?? throw new SubscriberNotFoundException();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billingGateway.FindCustomerByReferenceAsync(subscriber.BuyerId, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            customer = await _billingGateway.CreateCustomerAsync(
                new NewBillingCustomer(subscriber.BuyerId, subscriber.Email, FirstNameFor(subscriber), PlaceholderLastName),
                cancellationToken);

            _logger.LogInformation("Created billing customer {CustomerId}.", customer.Id);
            return customer;
        }
        catch (BillingRequestRejectedException)
        {
            // The provider allows one customer per reference. If a concurrent request created it
            // between our lookup and our create, use that customer.
            customer = await _billingGateway.FindCustomerByReferenceAsync(subscriber.BuyerId, cancellationToken);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    private static CustomerSubscription? FindCurrent(IEnumerable<CustomerSubscription> subscriptions, SubscriptionPlan plan)
    {
        return subscriptions
            .Where(s => !s.HasEnded && string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .FirstOrDefault();
    }

    /// <summary>
    /// Builds the reference for the customer's next subscription to a plan:
    /// <c>eshop-{customerId}-{planHandle}-{n}</c>, where n is one more than the highest n already
    /// used. It is derived purely from provider state, so concurrent requests compute the same value
    /// and the provider's uniqueness rule lets exactly one of them through. The counter exists
    /// because an ended subscription keeps its reference, and the shopper may subscribe again.
    /// </summary>
    private static string NextSubscriptionReference(long customerId, string planHandle, IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = string.Create(CultureInfo.InvariantCulture, $"eshop-{customerId}-{planHandle}-");

        var lastUsed = 0;
        foreach (var subscription in subscriptions)
        {
            var reference = subscription.Reference;
            if (reference is not null
                && reference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(reference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var used)
                && used > lastUsed)
            {
                lastUsed = used;
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"{prefix}{lastUsed + 1}");
    }

    private static string FirstNameFor(Subscriber subscriber)
    {
        var separator = subscriber.Email.IndexOf('@');
        return separator > 0 ? subscriber.Email[..separator] : subscriber.BuyerId;
    }
}
