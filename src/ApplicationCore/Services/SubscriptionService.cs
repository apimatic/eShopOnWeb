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
/// Subscription use cases. The billing system is the only store: the shopper is linked to their
/// customer record by a reference derived from the user name, so nothing is lost on restart.
/// </summary>
/// <remarks>
/// Duplicates are prevented twice over. Requests for one shopper are serialized within this process,
/// and the references sent to the billing system are deterministic, so when two processes race the
/// billing system refuses the second write and we return what the first one made.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const string ReferencePrefix = "eshop:";

    // Striped rather than one lock per user, so memory stays bounded.
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IBillingGateway _billing;

    public SubscriptionService(IBillingGateway billing)
    {
        _billing = billing;
    }

    /// <summary>The billing-system customer reference for a user. Stable across restarts and databases.</summary>
    public static string CustomerReferenceFor(string userName) => ReferencePrefix + userName.Trim().ToLowerInvariant();

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle,
        CancellationToken cancellationToken = default)
    {
        // Only plans from the configured product family can be bought through the shop.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new PlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException(new[]
            {
                $"Plan '{plan.Handle}' requires a payment method, which this shop cannot collect."
            });
        }

        var reference = CustomerReferenceFor(shopper.UserName);
        var gate = Locks[(uint)reference.GetHashCode() % Locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customerId = await EnsureCustomerAsync(shopper, reference, cancellationToken);
            var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);

            var existing = FindLive(subscriptions, plan.Handle);
            if (existing is not null)
            {
                return new SubscribeResult(existing, Created: false);
            }

            return await CreateSubscriptionAsync(customerId, plan.Handle,
                NextSubscriptionReference(reference, plan.Handle, subscriptions), cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Shopper shopper,
        CancellationToken cancellationToken = default)
    {
        // Reading never creates a customer: someone who has not subscribed simply has none.
        var customerId = await _billing.FindCustomerIdAsync(CustomerReferenceFor(shopper.UserName), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    private async Task<long> EnsureCustomerAsync(Shopper shopper, string reference, CancellationToken cancellationToken)
    {
        var customerId = await _billing.FindCustomerIdAsync(reference, cancellationToken);
        if (customerId is not null)
        {
            return customerId.Value;
        }

        // eShopOnWeb users have no name fields; the billing system requires both.
        var customer = new NewBillingCustomer(reference, shopper.Email, shopper.Email.Split('@')[0], "Shopper");
        try
        {
            // Once a write is sent it is not abandoned just because the caller went away.
            return await _billing.CreateCustomerAsync(customer, CancellationToken.None);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            // Another process may have created it first, or ours succeeded and the reply was lost.
            var winner = await TryReadAsync(() => _billing.FindCustomerIdAsync(reference, CancellationToken.None));
            if (winner is null)
            {
                throw;
            }

            return winner.Value;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customerId, planHandle, reference, CancellationToken.None);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingUnavailableException)
        {
            var existing = await TryReadAsync(async () =>
                FindLive(await _billing.ListSubscriptionsAsync(customerId, CancellationToken.None), planHandle));
            if (existing is null)
            {
                throw;
            }

            // Ours if it carries our reference and the reply was merely lost.
            var created = ex is BillingUnavailableException && existing.Reference == reference;
            return new SubscribeResult(existing, created);
        }
    }

    // A failed follow-up read must not hide the original error.
    private static async Task<T?> TryReadAsync<T>(Func<Task<T?>> read)
    {
        try
        {
            return await read();
        }
        catch (BillingException)
        {
            return default;
        }
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s => s.IsLive && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    // "{customer}:{plan}:{n}". The number moves on after a cancellation so the shopper can subscribe
    // again, while concurrent requests still compute the same value.
    private static string NextSubscriptionReference(string customerReference, string planHandle,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = $"{customerReference}:{planHandle}:";
        var highest = subscriptions
            .Where(s => s.Reference is not null && s.Reference.StartsWith(prefix, StringComparison.Ordinal))
            .Select(s => int.TryParse(s.Reference!.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (highest + 1).ToString(CultureInfo.InvariantCulture);
    }
}
