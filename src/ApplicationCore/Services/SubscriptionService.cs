using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Keeps no local state: the billing provider is the system of record and is found again through
/// <see cref="BillingReferences"/>, so this stays correct across restarts and multiple app instances.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxCreateAttempts = 3;
    private const int MaxLookupAttempts = 4;
    private const int MaxPendingLookups = 20;
    private static readonly TimeSpan LookupDelay = TimeSpan.FromMilliseconds(300);

    private readonly IBillingGateway _billing;
    private readonly IShopperDirectory _shoppers;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, IShopperDirectory shoppers, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _shoppers = shoppers;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customerId = await _billing.FindCustomerIdAsync(BillingReferences.ForCustomer(userName), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.IsCurrent)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var shopper = await _shoppers.FindAsync(userName) ?? throw new ShopperNotFoundException();

        // Only plans of the configured catalog may be subscribed to, not just any product on the billing site.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => IsSameHandle(p.Handle, planHandle.Trim()))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = BillingReferences.ForCustomer(shopper.UserName);
        var customerId = await _billing.FindCustomerIdAsync(customerReference, cancellationToken);
        IReadOnlyList<CustomerSubscription> subscriptions = customerId is null
            ? Array.Empty<CustomerSubscription>()
            : await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);

        var existing = subscriptions.FirstOrDefault(s => IsCurrentOn(s, plan));
        if (existing is not null)
        {
            existing = await WaitUntilCreatedAsync(existing, cancellationToken);
        }
        if (existing is not null && IsCurrentOn(existing, plan))
        {
            return new SubscribeResult(existing, Created: false);
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException($"Plan '{plan.Handle}' requires a payment method, which is not supported yet");
        }

        customerId ??= await EnsureCustomerAsync(shopper, customerReference, cancellationToken);

        var usedReferences = subscriptions
            .Where(s => s.Reference is not null)
            .Select(s => s.Reference!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return await CreateSubscriptionAsync(customerId.Value, customerReference, plan, usedReferences, cancellationToken);
    }

    private async Task<long> EnsureCustomerAsync(Shopper shopper, string reference, CancellationToken cancellationToken)
    {
        // The provider requires both names, but eShopOnWeb does not collect them.
        var customer = new NewBillingCustomer(reference, shopper.Email.Split('@')[0], "Shopper", shopper.Email);
        try
        {
            return await _billing.CreateCustomerAsync(customer, cancellationToken);
        }
        catch (BillingRejectedException ex) when (ex.IsReferenceTaken)
        {
            // A concurrent request created the customer first.
            var customerId = await FindCreatedAsync(() => _billing.FindCustomerIdAsync(reference, cancellationToken), cancellationToken);
            return customerId ?? throw new BillingUnavailableException("The customer exists but could not be read back", ex);
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(long customerId, string customerReference, SubscriptionPlan plan,
        HashSet<string> usedReferences, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxCreateAttempts; attempt++)
        {
            var reference = NextReference(customerReference, plan.Handle, usedReferences);
            CustomerSubscription? found;
            var createdByThisRequest = false;
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customerId, plan.Handle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}", created.Id, plan.Handle);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingRejectedException ex) when (ex.IsReferenceTaken)
            {
                // A concurrent request won the race; return what it created.
                found = await FindCreatedAsync(() => _billing.FindSubscriptionAsync(reference, cancellationToken), cancellationToken)
                    ?? throw new BillingUnavailableException("The subscription exists but could not be read back", ex);
            }
            catch (BillingUnavailableException)
            {
                // The outcome is unknown, e.g. a timeout after the provider had processed the request.
                _logger.LogWarning("Creating a subscription to plan {PlanHandle} had no clear outcome; checking whether it exists", plan.Handle);
                found = await _billing.FindSubscriptionAsync(reference, cancellationToken);
                if (found is null)
                {
                    throw; // Safe for the shopper to retry: the same reference will be used again.
                }
                createdByThisRequest = true;
            }

            found = await WaitUntilCreatedAsync(found, cancellationToken);
            if (found is null)
            {
                continue; // The other request failed after all, which freed the reference.
            }
            if (IsCurrentOn(found, plan))
            {
                return new SubscribeResult(found, createdByThisRequest);
            }

            // The reference belongs to a subscription that has ended or moved to another plan meanwhile.
            usedReferences.Add(reference);
        }

        throw new BillingUnavailableException($"No free subscription reference after {MaxCreateAttempts} attempts");
    }

    private static string NextReference(string customerReference, string planHandle, HashSet<string> usedReferences)
    {
        for (var sequence = 1; ; sequence++)
        {
            var reference = BillingReferences.ForSubscription(customerReference, planHandle, sequence);
            if (!usedReferences.Contains(reference))
            {
                return reference;
            }
        }
    }

    /// <summary>
    /// A subscription another request is still creating is visible as pending, without e.g. its billing date.
    /// </summary>
    /// <returns>The up-to-date subscription, or null when its creation failed and it is gone.</returns>
    private async Task<CustomerSubscription?> WaitUntilCreatedAsync(CustomerSubscription subscription, CancellationToken cancellationToken)
    {
        var current = subscription;
        for (var lookup = 0; lookup < MaxPendingLookups && current is { IsPending: true, Reference: not null }; lookup++)
        {
            await Task.Delay(LookupDelay, cancellationToken);
            current = await _billing.FindSubscriptionAsync(current.Reference, cancellationToken);
        }
        return current;
    }

    /// <summary>A record can be reported as taken slightly before a lookup returns it.</summary>
    private static async Task<T?> FindCreatedAsync<T>(Func<Task<T?>> find, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var found = await find();
            if (found is not null || attempt == MaxLookupAttempts)
            {
                return found;
            }
            await Task.Delay(LookupDelay, cancellationToken);
        }
    }

    private static bool IsCurrentOn(CustomerSubscription subscription, SubscriptionPlan plan) =>
        subscription.IsCurrent && IsSameHandle(subscription.PlanHandle, plan.Handle);

    private static bool IsSameHandle(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
