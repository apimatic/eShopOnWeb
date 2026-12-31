using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. Nothing is stored locally: the billing system is the system of record,
/// and idempotency rests on references derived from the user name, which the billing system
/// keeps unique. That holds across restarts and across multiple application instances.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    // Serializes sign-ups per shopper within this process, so a double-click is resolved
    // locally instead of racing at the billing system. Striped to keep memory bounded.
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly TimeSpan[] DefaultRecoveryDelays =
    {
        TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)
    };

    private readonly IBillingGateway _billing;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeSpan[] _recoveryDelays;

    public SubscriptionService(IBillingGateway billing, IAppLogger<SubscriptionService> logger,
        TimeSpan[]? recoveryDelays = null)
    {
        _billing = billing;
        _logger = logger;
        _recoveryDelays = recoveryDelays ?? DefaultRecoveryDelays;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(CustomerReference(subscriber.UserName), cancellationToken);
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
            ?? throw new BillingException(BillingError.PlanNotFound, $"There is no subscription plan '{planHandle}'.");

        var customerReference = CustomerReference(subscriber.UserName);
        var gate = Locks[(uint)customerReference.GetHashCode() % (uint)Locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(customerReference, subscriber, cancellationToken);
            var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

            var existing = subscriptions.FirstOrDefault(s => s.IsLive &&
                string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return new SubscribeResult(existing, Created: false);
            }

            if (plan.RequiresPaymentMethod)
            {
                throw new BillingException(BillingError.PaymentMethodRequired,
                    $"Plan '{plan.Handle}' requires a payment method, which is not supported yet.");
            }

            var reference = NextSubscriptionReference(customerReference, plan.Handle, subscriptions);
            return await CreateSubscriptionAsync(customer, plan, reference);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(string reference, Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var email = subscriber.Email;
        var firstName = email.Split('@')[0];
        try
        {
            // Writes are not tied to the caller's token: abandoning one midway leaves its outcome unknown.
            return await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, firstName, "eShopOnWeb", email), CancellationToken.None);
        }
        catch (BillingException ex) when (MayHaveSucceeded(ex))
        {
            _logger.LogWarning("Creating billing customer {Reference} failed ({Error}); checking whether it exists.",
                reference, ex.Error);
            var recovered = await RecoverAsync(() => _billing.FindCustomerAsync(reference));
            if (recovered is null)
            {
                throw;
            }

            return recovered;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        string reference)
    {
        try
        {
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, CancellationToken.None);
            _logger.LogInformation("Created subscription {SubscriptionId} to {Plan} for customer {CustomerId}.",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (MayHaveSucceeded(ex))
        {
            // Either another request took the reference first, or our response was lost.
            _logger.LogWarning("Creating subscription {Reference} failed ({Error}); checking whether it exists.",
                reference, ex.Error);
            var recovered = await RecoverAsync(() => _billing.FindSubscriptionAsync(reference));
            if (recovered is null || recovered.CustomerId != customer.Id || !recovered.IsLive)
            {
                throw;
            }

            return new SubscribeResult(recovered, Created: false);
        }
    }

    private static bool MayHaveSucceeded(BillingException ex) =>
        ex.Error is BillingError.Conflict or BillingError.Unavailable or BillingError.UnexpectedResponse;

    // A competing request may still be in flight when ours is refused, so look more than once.
    private async Task<T?> RecoverAsync<T>(Func<Task<T?>> find) where T : class
    {
        foreach (var delay in _recoveryDelays)
        {
            await Task.Delay(delay);
            try
            {
                var found = await find();
                if (found is not null)
                {
                    return found;
                }
            }
            catch (BillingException ex)
            {
                _logger.LogWarning("Could not verify the outcome of a billing write ({Error}).", ex.Error);
            }
        }

        return null;
    }

    /// <summary>
    /// The billing customer reference for a user. Based on the user name rather than the identity
    /// key so that it survives the identity store being re-seeded.
    /// </summary>
    public static string CustomerReference(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToUpperInvariant()));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    // Canceled subscriptions keep their reference, so each new sign-up to a plan takes the next number.
    // Concurrent requests see the same history, pick the same number, and only one can win.
    private static string NextSubscriptionReference(string customerReference, string planHandle,
        IEnumerable<CustomerSubscription> history)
    {
        var prefix = $"{customerReference}:{planHandle}:";
        var last = history
            .Select(s => s.Reference)
            .Where(r => r is not null && r.StartsWith(prefix, StringComparison.Ordinal))
            .Select(r => int.TryParse(r!.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return prefix + (last + 1).ToString(CultureInfo.InvariantCulture);
    }
}
