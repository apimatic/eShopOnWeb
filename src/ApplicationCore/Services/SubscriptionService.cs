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

/// <summary>
/// Subscription use cases. Nothing is stored locally: the billing system is the system of record, and a shopper
/// is found there again through a reference derived from their user name.
/// </summary>
/// <remarks>
/// Duplicates are prevented in three layers:
/// <list type="number">
/// <item>requests of one shopper are serialized within this process;</item>
/// <item>an existing customer or live subscription is returned instead of creating another;</item>
/// <item>the billing system keeps customer and subscription references unique, which settles races between
/// processes and lets us recover when a write succeeded but its response was lost.</item>
/// </list>
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const string ReferenceNamespace = "eshop:";
    private const string DefaultLastName = "Shopper";

    private readonly ISubscriptionBillingGateway _gateway;
    private readonly KeyedLock _locks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway gateway,
        KeyedLock locks,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _locks = locks;
        _logger = logger;
    }

    public static string CustomerReferenceFor(Shopper shopper) =>
        ReferenceNamespace + shopper.UserName.Trim().ToLowerInvariant();

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _gateway.ListPlansAsync(cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle,
        CancellationToken cancellationToken = default)
    {
        // Only plans on offer can be subscribed to, never an arbitrary product of the billing site.
        var plans = await _gateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = CustomerReferenceFor(shopper);
        using var _ = await _locks.AcquireAsync(customerReference, cancellationToken);

        var customer = await EnsureCustomerAsync(shopper, customerReference, cancellationToken);

        var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        // Maxio would accept this and invoice instead, quietly bypassing what the merchant asked of the plan.
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var request = new NewSubscription(customer.Id, plan.Handle,
            NextReference(subscriptions, $"{customerReference}:{plan.Handle}:"));
        try
        {
            var created = await _gateway.CreateSubscriptionAsync(request, cancellationToken);
            _logger.LogInformation("Created subscription {0} to plan {1} for billing customer {2}.",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Either another process subscribed this shopper first, or our request went through and only
            // the response was lost. Both show up as a live subscription; otherwise the failure is real.
            var winner = await TryReadBackAsync(async () =>
                FindLive(await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken), plan.Handle));
            if (winner is null) throw;

            _logger.LogWarning("Creating a subscription failed, but billing customer {0} holds subscription {1} to plan {2}.",
                customer.Id, winner.Id, plan.Handle);
            return new SubscribeResult(winner, Created: false);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Shopper shopper,
        CancellationToken cancellationToken = default)
    {
        var customer = await _gateway.FindCustomerAsync(CustomerReferenceFor(shopper), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Shopper shopper, string reference,
        CancellationToken cancellationToken)
    {
        var customer = await _gateway.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null) return customer;

        // eShopOnWeb accounts carry no personal name, which the billing system requires.
        var firstName = shopper.Email.Split('@')[0];
        var newCustomer = new NewBillingCustomer(reference,
            string.IsNullOrWhiteSpace(firstName) ? shopper.UserName : firstName,
            DefaultLastName,
            shopper.Email);
        try
        {
            customer = await _gateway.CreateCustomerAsync(newCustomer, cancellationToken);
            _logger.LogInformation("Created billing customer {0}.", customer.Id);
            return customer;
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            var winner = await TryReadBackAsync(() => _gateway.FindCustomerAsync(reference, cancellationToken));
            if (winner is null) throw;
            return winner;
        }
    }

    // A failure while reading back must not replace the original, more informative one.
    private async Task<T?> TryReadBackAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not read back from the billing system: {0}", ex.Message);
            return null;
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.IsLive && string.Equals(s.PlanHandle, planHandle, StringComparison.Ordinal));

    // Ended subscriptions keep their reference, so each new enrollment in a plan takes the next number. Two
    // processes enrolling at once compute the same number and the billing system accepts only one of them.
    private static string NextReference(IEnumerable<CustomerSubscription> subscriptions, string prefix)
    {
        var highest = subscriptions
            .Select(s => s.Reference)
            .Where(r => r is not null && r.StartsWith(prefix, StringComparison.Ordinal))
            .Select(r => int.TryParse(r!.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (highest + 1).ToString(CultureInfo.InvariantCulture);
    }
}
