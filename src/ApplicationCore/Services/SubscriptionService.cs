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

/// <remarks>
/// The billing system is the only store: nothing is persisted locally. Customers and subscriptions carry
/// references derived from the user and plan, and the billing system enforces that references are unique. That is
/// what makes subscribing idempotent across double-clicks, retries, restarts and multiple app instances:
/// concurrent requests compute the same reference, one wins, and the others read back the winner.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MaxSubscribeAttempts = 3;

    // A reference is reported as taken before the record holding it is readable, and a new subscription is readable
    // before its signup has completed.
    private static readonly TimeSpan[] ReadBackDelays =
    {
        TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)
    };

    private readonly ISubscriptionBillingGateway _billing;
    private readonly ISubscriberDirectory _subscribers;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billing,
        ISubscriberDirectory subscribers,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _subscribers = subscribers;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        var customerId = await _billing.FindCustomerAsync(CustomerReference(subscriber), cancellationToken);
        if (customerId == null)
        {
            return Array.Empty<Subscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions
            .OrderBy(s => s.HasEnded)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        // Only plans on offer may be bought, not everything that happens to exist in the billing system.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        // Checked here because subscriptions are billed by invoice, and the billing system does not enforce this
        // plan setting for invoiced subscriptions.
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var customerReference = CustomerReference(subscriber);
        var customerId = await EnsureCustomerAsync(customerReference, subscriber.Email, cancellationToken);

        for (var attempt = 1; attempt <= MaxSubscribeAttempts; attempt++)
        {
            var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
            var current = subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);
            if (current is { IsPending: true, Reference: not null })
            {
                current = await ReadBackAsync(ct => _billing.FindSubscriptionAsync(current.Reference, ct), IsSettled, cancellationToken);
                if (current is not { HasEnded: false })
                {
                    continue; // that signup failed after all
                }
            }
            if (current != null)
            {
                return new SubscribeResult(current, Created: false);
            }

            var reference = NextSubscriptionReference($"{customerReference}-{plan.Handle}-", subscriptions);
            try
            {
                var created = await _billing.CreateSubscriptionAsync(customerId, plan.Handle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}",
                    created.Id, plan.Handle, customerId);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingRejectedException ex)
            {
                var winner = await ReadBackAsync(ct => _billing.FindSubscriptionAsync(reference, ct),
                    s => IsSettled(s) || (s == null && !ex.ReferenceTaken), cancellationToken);
                if (winner is { HasEnded: false })
                {
                    return new SubscribeResult(winner, Created: false);
                }
                if (winner == null && !ex.ReferenceTaken)
                {
                    throw;
                }

                // The request that held the reference failed, or its subscription has since ended: start over.
                _logger.LogWarning("Subscription reference {Reference} was taken but holds no live subscription (attempt {Attempt})",
                    reference, attempt);
            }
        }

        throw new BillingUnavailableException($"Could not settle a subscription to plan '{plan.Handle}' for billing customer {customerId}");
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName)
        => await _subscribers.FindAsync(userName) ?? throw new SubscriberNotFoundException();

    private async Task<long> EnsureCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var existing = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (existing != null)
        {
            return existing.Value;
        }

        try
        {
            return await _billing.CreateCustomerAsync(reference, email, cancellationToken);
        }
        catch (BillingRejectedException ex)
        {
            var winner = await ReadBackAsync(ct => _billing.FindCustomerAsync(reference, ct),
                id => id != null || !ex.ReferenceTaken, cancellationToken);
            if (winner != null)
            {
                return winner.Value;
            }
            if (ex.ReferenceTaken)
            {
                throw new BillingUnavailableException("A concurrent request to create the billing customer did not complete", ex);
            }
            throw;
        }
    }

    private static bool IsSettled(Subscription? subscription) => subscription is { IsPending: false };

    /// <summary>
    /// Reads until the result is final or patience runs out, and returns the last result either way.
    /// </summary>
    private static async Task<T?> ReadBackAsync<T>(Func<CancellationToken, Task<T?>> read, Func<T?, bool> isFinal, CancellationToken cancellationToken)
    {
        var result = await read(cancellationToken);
        foreach (var delay in ReadBackDelays)
        {
            if (isFinal(result))
            {
                break;
            }
            await Task.Delay(delay, cancellationToken);
            result = await read(cancellationToken);
        }
        return result;
    }

    /// <summary>
    /// Hashed so that the reference has a fixed length and character set and does not itself disclose the user name.
    /// </summary>
    private static string CustomerReference(Subscriber subscriber)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(subscriber.Key));
        return $"eshoponweb-shopper-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }

    /// <summary>
    /// An ended subscription keeps its reference forever, so subscribing again needs the next number in the sequence.
    /// </summary>
    private static string NextSubscriptionReference(string prefix, IEnumerable<Subscription> subscriptions)
    {
        var last = subscriptions
            .Where(s => s.Reference != null && s.Reference.StartsWith(prefix, StringComparison.Ordinal))
            .Select(s => int.TryParse(s.Reference![prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
        return prefix + (last + 1).ToString(CultureInfo.InvariantCulture);
    }
}
