using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Enrols shoppers in recurring plans.
/// </summary>
/// <remarks>
/// Nothing is stored locally. Customer and subscription references are derived from the user and plan,
/// and the billing system enforces that they are unique. That makes subscribing idempotent across
/// double-clicks, retries, restarts and multiple app instances without a lock or mapping table.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxAttempts = 3;
    private const int MaxLookups = 5;
    private static readonly TimeSpan LookupDelay = TimeSpan.FromMilliseconds(500);

    private readonly IBillingGateway _billing;
    private readonly IShopperAccountLookup _shoppers;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, IShopperAccountLookup shoppers, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _shoppers = shoppers;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.GetPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string? userName, CancellationToken cancellationToken = default)
    {
        var shopper = await GetShopperAsync(userName);
        var customerId = await _billing.FindCustomerAsync(CustomerReferenceFor(shopper), cancellationToken);

        return customerId is null
            ? Array.Empty<Subscription>()
            : await _billing.GetCustomerSubscriptionsAsync(customerId.Value, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(string? userName, string planHandle, CancellationToken cancellationToken = default)
    {
        var shopper = await GetShopperAsync(userName);

        var plans = await _billing.GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle) ?? throw new SubscriptionPlanNotFoundException(planHandle);
        if (plan.RequiresPaymentMethod)
        {
            throw new SubscriptionRejectedException($"The plan '{plan.Handle}' requires a payment method, which is not supported yet");
        }

        var customerReference = CustomerReferenceFor(shopper);
        var customerId = await EnsureCustomerAsync(shopper, customerReference, cancellationToken);

        var takenReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var subscriptions = await _billing.GetCustomerSubscriptionsAsync(customerId, cancellationToken);
            var held = subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);
            if (held is { State: SubscriptionStates.Pending, Reference: not null })
            {
                // Another request is creating it right now; it may yet fail, in which case we start over.
                held = await WaitForSubscriptionAsync(held.Reference, cancellationToken);
                if (held is null or { HasEnded: true })
                {
                    continue;
                }
            }

            if (held is not null)
            {
                return new SubscribeResult(held, Created: false);
            }

            takenReferences.UnionWith(subscriptions.Select(s => s.Reference).OfType<string>());
            var reference = NextSubscriptionReference(customerReference, plan.Handle, takenReferences);

            var created = await _billing.TryCreateSubscriptionAsync(customerId, plan.Handle, reference, cancellationToken);
            if (created is not null)
            {
                _logger.LogInformation("Created subscription {0} to plan {1}", created.Id, plan.Handle);
                return new SubscribeResult(created, Created: true);
            }

            // Another request (or an earlier attempt whose response was lost) got there first.
            var winner = await WaitForSubscriptionAsync(reference, cancellationToken);
            if (winner is { HasEnded: false })
            {
                return new SubscribeResult(winner, Created: false);
            }

            if (winner is not null)
            {
                takenReferences.Add(reference);
            }
        }

        throw new BillingUnavailableException("The subscription could not be confirmed with the billing system");
    }

    private async Task<ShopperAccount> GetShopperAsync(string? userName)
    {
        var shopper = string.IsNullOrEmpty(userName) ? null : await _shoppers.FindByUserNameAsync(userName);
        return shopper ?? throw new ShopperNotFoundException();
    }

    private async Task<long> EnsureCustomerAsync(ShopperAccount shopper, string reference, CancellationToken cancellationToken)
    {
        // The store does not collect names, but the billing system requires them.
        var customer = new NewBillingCustomer(reference, shopper.Email.Split('@')[0], "Shopper", shopper.Email);

        return await _billing.FindCustomerAsync(reference, cancellationToken)
            ?? await _billing.TryCreateCustomerAsync(customer, cancellationToken)
            ?? await _billing.FindCustomerAsync(reference, cancellationToken)
            ?? throw new BillingUnavailableException("The billing customer could not be confirmed with the billing system");
    }

    /// <summary>
    /// Waits for a subscription being created elsewhere to appear and settle, so that the shopper is
    /// told its final state and billing date.
    /// </summary>
    private async Task<Subscription?> WaitForSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        for (var lookup = 1; ; lookup++)
        {
            var subscription = await _billing.FindSubscriptionAsync(reference, cancellationToken);
            if (subscription is not null and not { State: SubscriptionStates.Pending } || lookup == MaxLookups)
            {
                return subscription;
            }

            await Task.Delay(LookupDelay, cancellationToken);
        }
    }

    /// <summary>
    /// Keyed on the user name, as baskets and orders are. It is hashed because references travel in
    /// URLs, where an email address would end up in logs.
    /// </summary>
    private static string CustomerReferenceFor(ShopperAccount shopper)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(shopper.UserName.ToUpperInvariant()));
        return $"eshopweb-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }

    /// <summary>
    /// References stay reserved after a subscription ends, so each re-subscription takes the next number.
    /// Concurrent requests compute the same value, which is what lets only one of them succeed.
    /// </summary>
    private static string NextSubscriptionReference(string customerReference, string planHandle, HashSet<string> taken)
    {
        for (var sequence = 1; ; sequence++)
        {
            var reference = $"{customerReference}-{planHandle}-{sequence}";
            if (!taken.Contains(reference))
            {
                return reference;
            }
        }
    }
}
