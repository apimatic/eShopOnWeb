using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    private const int MaxPendingChecks = 5;
    private static readonly TimeSpan PendingCheckDelay = TimeSpan.FromMilliseconds(500);

    private readonly IBillingGateway _billing;
    private readonly KeyedLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, KeyedLock locks, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _locks = locks;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Shopper shopper,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(BillingReferences.ForCustomer(shopper.UserName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = BillingReferences.ForCustomer(shopper.UserName);

        // Stops a double-click racing itself on this instance. Across instances, the billing
        // system's unique customer and subscription references do the same job.
        using var _ = await _locks.AcquireAsync(customerReference, cancellationToken);

        var customer = await EnsureCustomerAsync(shopper, customerReference, cancellationToken);

        var (current, subscriptions) = await FindSettledAsync(customer.Id, plan.Handle, cancellationToken);
        if (current is not null)
        {
            return new SubscribeResult(current, Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var reference = BillingReferences.ForSubscription(customerReference, plan.Handle, subscriptions);
        try
        {
            // A write is not abandoned if the client disconnects, as that would leave its outcome unknown.
            var created = await _billing.CreateSubscriptionAsync(
                new NewSubscription(customer.Id, plan.Handle, reference), CancellationToken.None);

            _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}", created.Id, plan.Handle);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex)
        {
            // It may have been applied anyway (timeout), or another instance may have won the race.
            var existing = await TryFindLiveAsync(customer.Id, plan.Handle);
            if (existing is null)
            {
                throw;
            }

            _logger.LogWarning("Creating a subscription to {PlanHandle} reported an error, but subscription {SubscriptionId} exists",
                plan.Handle, existing.Id);
            return new SubscribeResult(existing,
                Created: ex is BillingUnavailableException && existing.Reference == reference);
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Shopper shopper, string reference,
        CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var (firstName, lastName) = NameFrom(shopper.Email);
        try
        {
            return await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, firstName, lastName, shopper.Email), CancellationToken.None);
        }
        catch (BillingException)
        {
            // The reference is unique, so if it is taken now a concurrent request created it.
            var existing = await _billing.FindCustomerAsync(reference, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    /// <summary>
    /// Finds the live subscription to a plan. One that another request is still creating is given
    /// a moment to finish, so that its state and next billing date can be confirmed to the shopper.
    /// </summary>
    private async Task<(CustomerSubscription? Current, IReadOnlyList<CustomerSubscription> All)> FindSettledAsync(
        long customerId, string planHandle, CancellationToken cancellationToken)
    {
        for (var check = 1; ; check++)
        {
            var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
            var current = FindLive(subscriptions, planHandle);
            if (current is null || !SubscriptionStates.IsPending(current.State) || check == MaxPendingChecks)
            {
                return (current, subscriptions);
            }

            await Task.Delay(PendingCheckDelay, cancellationToken);
        }
    }

    private async Task<CustomerSubscription?> TryFindLiveAsync(long customerId, string planHandle)
    {
        try
        {
            return (await FindSettledAsync(customerId, planHandle, CancellationToken.None)).Current;
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not verify the outcome of a subscription request: {Reason}", ex.Message);
            return null;
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.IsLive && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    // eShop accounts have no name fields, but the billing system requires both.
    private static (string FirstName, string LastName) NameFrom(string email)
    {
        var parts = email.Split('@')[0]
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(CultureInfo.InvariantCulture.TextInfo.ToTitleCase)
            .ToArray();

        return parts.Length switch
        {
            0 => ("eShop", "Shopper"),
            1 => (parts[0], "Shopper"),
            _ => (parts[0], string.Join(' ', parts.Skip(1)))
        };
    }
}
