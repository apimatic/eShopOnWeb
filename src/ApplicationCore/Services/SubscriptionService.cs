using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribes shoppers to plans. No state is kept locally: customers and subscriptions are found again through
/// references derived from the user name and plan. The billing system enforces that references are unique, which is
/// what makes subscribing idempotent across double-clicks, retries, restarts and multiple app instances.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxSubscribeAttempts = 3;

    // How long to wait for a concurrent request that has claimed a reference but not finished yet.
    private static readonly TimeSpan[] _pollDelays =
        { TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3) };

    private readonly IBillingGateway _billingGateway;
    private readonly IUserEmailLookup _userEmailLookup;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway,
        IUserEmailLookup userEmailLookup,
        IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _userEmailLookup = userEmailLookup;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return _billingGateway.ListPlansAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customer = await _billingGateway.FindCustomerAsync(GetCustomerReference(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<Subscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = GetCustomerReference(userName);
        var customer = await _billingGateway.FindCustomerAsync(customerReference, cancellationToken);

        for (var attempt = 1; attempt <= MaxSubscribeAttempts; attempt++)
        {
            var subscriptions = customer is null
                ? Array.Empty<Subscription>()
                : await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);

            var current = subscriptions.FirstOrDefault(s =>
                !s.HasEnded && string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));
            if (current is { IsPending: true, Reference: not null })
            {
                current = await WaitForSubscriptionAsync(current.Reference, waitIfMissing: false, cancellationToken);
                if (current is null or { HasEnded: true })
                {
                    continue; // The request that was creating it failed
                }
            }

            if (current is not null)
            {
                return new SubscribeResult(current, Created: false);
            }

            if (plan.RequiresPaymentMethod)
            {
                // Checked here because the billing system does not enforce it for invoiced subscriptions.
                throw new BillingRequestRejectedException(
                    $"The plan '{plan.Handle}' requires a payment method, which cannot be captured here yet.");
            }

            customer ??= await CreateCustomerAsync(userName, customerReference, cancellationToken);

            var reference = GetNextSubscriptionReference(customerReference, plan.Handle, subscriptions);
            try
            {
                var created = await _billingGateway.CreateSubscriptionAsync(
                    new NewSubscription(reference, customer.Id, plan.Handle), cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}", created.Id, plan.Handle);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingRequestRejectedException ex)
            {
                var existing = await WaitForSubscriptionAsync(reference, waitIfMissing: ex.IsReferenceConflict, cancellationToken);
                if (existing is { HasEnded: false })
                {
                    return new SubscribeResult(existing, Created: false);
                }

                if (!ex.IsReferenceConflict)
                {
                    throw;
                }

                // Either the reference belongs to a subscription that has just ended, or the request that
                // claimed it failed. Both are resolved by starting over from a fresh list.
                _logger.LogWarning("Subscription reference {Reference} is taken but not current (attempt {Attempt})", reference, attempt);
            }
        }

        throw new BillingUnavailableException("Your subscription is still being processed. Please try again in a moment.");
    }

    private async Task<BillingCustomer> CreateCustomerAsync(string userName, string reference, CancellationToken cancellationToken)
    {
        var email = await _userEmailLookup.GetEmailAsync(userName);
        if (string.IsNullOrWhiteSpace(email))
        {
            email = userName; // User names are email addresses in this app
        }

        // The app does not collect names, but the billing system requires both.
        var newCustomer = new NewBillingCustomer(reference, FirstName: email.Split('@')[0], LastName: "Customer", email);

        try
        {
            var customer = await _billingGateway.CreateCustomerAsync(newCustomer, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (BillingRequestRejectedException ex)
        {
            var existing = await PollAsync(() => _billingGateway.FindCustomerAsync(reference, cancellationToken),
                keepWaiting: customer => customer is null && ex.IsReferenceConflict, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    /// <summary>
    /// Reads a subscription that a concurrent request may still be creating, giving that request time to finish.
    /// </summary>
    private Task<Subscription?> WaitForSubscriptionAsync(string reference, bool waitIfMissing, CancellationToken cancellationToken)
    {
        return PollAsync(() => _billingGateway.FindSubscriptionAsync(reference, cancellationToken),
            keepWaiting: subscription => subscription?.IsPending ?? waitIfMissing, cancellationToken);
    }

    private static async Task<T?> PollAsync<T>(Func<Task<T?>> find, Func<T?, bool> keepWaiting, CancellationToken cancellationToken)
        where T : class
    {
        var found = await find();
        foreach (var delay in _pollDelays)
        {
            if (!keepWaiting(found))
            {
                break;
            }

            await Task.Delay(delay, cancellationToken);
            found = await find();
        }

        return found;
    }

    /// <summary>
    /// The user name identifies shoppers throughout the app (see basket and order buyer ids) and, unlike the user's id,
    /// is what the API token carries. It is normalized the way ASP.NET Core Identity compares user names, because
    /// the token echoes whatever casing was typed at sign-in, and hashed to keep it opaque and of fixed length.
    /// </summary>
    private static string GetCustomerReference(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().Normalize().ToUpperInvariant()));
        return $"eshop-user-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }

    /// <summary>
    /// Returns "{customer}:{plan}:{n}", where n goes up each time the user re-subscribes after an earlier
    /// subscription ended. Concurrent requests see the same list and therefore compete for the same reference.
    /// </summary>
    private static string GetNextSubscriptionReference(string customerReference, string planHandle, IEnumerable<Subscription> existing)
    {
        var prefix = $"{customerReference}:{planHandle}:";
        var last = existing
            .Where(s => s.Reference is not null && s.Reference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(s => int.TryParse(s.Reference![prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
        return $"{prefix}{last + 1}";
    }
}
