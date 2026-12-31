using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Subscription billing with Maxio as the system of record. Nothing is persisted locally: customers and
/// subscriptions are tied to eShopOnWeb users through deterministic Maxio references, which Maxio keeps
/// unique. That makes every write safe to repeat, across retries, restarts and app instances.
/// </summary>
internal class MaxioSubscriptionService : ISubscriptionService
{
    private const string PlansCacheKey = "maxio-subscription-plans";
    private const int MaxSettleAttempts = 10;
    private static readonly TimeSpan _plansCacheDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _settleDelay = TimeSpan.FromMilliseconds(500);

    // Any other state, including one Maxio may add later, still counts as the shopper's subscription, so
    // that a shopper who is e.g. past due or on hold is never signed up (and billed) a second time.
    private static readonly HashSet<string> _endedStates = new() { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly MaxioClient _client;
    private readonly SubscribeLock _subscribeLock;
    private readonly IMemoryCache _cache;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioClient client,
        SubscribeLock subscribeLock,
        IMemoryCache cache,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _subscribeLock = subscribeLock;
        _cache = cache;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _cache.TryGetValue(PlansCacheKey, out IReadOnlyList<SubscriptionPlan>? plans) && plans is not null
            ? plans
            : await LoadPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerAsync(GetCustomerReference(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).Select(ToCustomerSubscription).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        var plan = await FindPlanAsync(planHandle, cancellationToken) ?? throw new SubscriptionPlanNotFoundException(planHandle);
        var customerReference = GetCustomerReference(subscriber);

        using var subscribeLock = await _subscribeLock.AcquireAsync(customerReference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, customerReference, cancellationToken);
        var (subscriptions, existing) = await FindCurrentAsync(customer.Id, plan, cancellationToken);
        if (existing is not null)
        {
            return new SubscribeResult(ToCustomerSubscription(existing), Created: false);
        }

        try
        {
            var created = await _client.CreateSubscriptionAsync(new MaxioNewSubscription(
                plan.Handle,
                customerReference,
                NextSubscriptionReference(subscriptions, customerReference, plan),
                // No card is captured here. Under Maxio's default "automatic" collection a cardless signup is
                // declined even when the plan needs no payment method, so those plans are invoiced instead.
                // Plans that do require one keep the site's default, leaving Maxio to enforce the requirement.
                plan.RequiresPaymentMethod ? null : "remittance"), cancellationToken);

            _logger.LogInformation("Created Maxio subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerId}",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(ToCustomerSubscription(created), Created: true);
        }
        catch (MaxioValidationException ex)
        {
            // The reference may have been taken by another app instance, or by an earlier attempt of this very
            // request whose response was lost. Either way the shopper is subscribed.
            var (_, winner) = await FindCurrentAsync(customer.Id, plan, cancellationToken);
            if (winner is not null)
            {
                return new SubscribeResult(ToCustomerSubscription(winner), Created: false);
            }

            _logger.LogWarning("Maxio rejected a subscription to plan {PlanHandle} for customer {CustomerId}: {Errors}",
                plan.Handle, customer.Id, ex.Message);
            throw new SubscriptionRejectedException(ex.Message, ex);
        }
    }

    private async Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        SubscriptionPlan? Find(IReadOnlyList<SubscriptionPlan> plans) => plans.FirstOrDefault(p => p.Handle == planHandle);

        // A miss may just mean the plan is newer than the cached catalog.
        return Find(await ListPlansAsync(cancellationToken)) ?? Find(await LoadPlansAsync(cancellationToken));
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> LoadPlansAsync(CancellationToken cancellationToken)
    {
        var currency = await GetSiteCurrencyAsync(cancellationToken);
        var products = await _client.ListProductsAsync(GetProductFamilyHandle(), cancellationToken);

        IReadOnlyList<SubscriptionPlan> plans = products
            .Where(p => !string.IsNullOrEmpty(p.Handle)) // handles are optional in Maxio, but how plans are chosen here
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                ToAmount(p.PriceInCents),
                currency,
                p.Interval,
                p.IntervalUnit ?? string.Empty,
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.Price)
            .ToList();

        return _cache.Set(PlansCacheKey, plans, _plansCacheDuration);
    }

    private string GetProductFamilyHandle()
    {
        try
        {
            return _options.Value.ProductFamilyHandle;
        }
        catch (OptionsValidationException ex)
        {
            throw new BillingUnavailableException(ex);
        }
    }

    /// <summary>Products carry no currency of their own; they are priced in the site's.</summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await _client.GetSiteAsync(cancellationToken))?.Currency;
        }
        catch (BillingUnavailableException)
        {
            return null; // already logged, and not worth failing the whole catalog for
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            // Maxio requires a name, which eShopOnWeb accounts do not have.
            var firstName = subscriber.UserName.Split('@')[0];
            return await _client.CreateCustomerAsync(
                new MaxioNewCustomer(firstName, "Shopper", subscriber.Email, reference), cancellationToken);
        }
        catch (MaxioValidationException ex)
        {
            // Lost a race for the unique reference, unless the customer is still missing.
            return await _client.FindCustomerAsync(reference, cancellationToken)
                ?? throw new SubscriptionRejectedException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Finds the customer's current subscription to the plan, among all their subscriptions. A signup in
    /// progress elsewhere is visible as "pending", without billing dates and able to fail still, so it is
    /// given a few seconds to settle.
    /// </summary>
    private async Task<(IReadOnlyList<MaxioSubscription> All, MaxioSubscription? Current)> FindCurrentAsync(
        long customerId, SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var all = await _client.ListSubscriptionsAsync(customerId, cancellationToken);
            var current = all.FirstOrDefault(s => s.Product?.Handle == plan.Handle && !_endedStates.Contains(s.State));
            if (current?.State != "pending" || attempt == MaxSettleAttempts)
            {
                return (all, current);
            }

            await Task.Delay(_settleDelay, cancellationToken);
        }
    }

    /// <summary>
    /// User names are unique and case-insensitive in ASP.NET Core Identity, and are what baskets and orders
    /// are keyed by. Unlike the generated user id they also survive a re-created identity database.
    /// </summary>
    private static string GetCustomerReference(Subscriber subscriber) => $"eshoponweb:{subscriber.UserName.ToLowerInvariant()}";

    /// <summary>
    /// Concurrent signups derive the same reference, so Maxio accepts only one of them. An ended subscription
    /// keeps its reference, hence the sequence number that lets a shopper subscribe again.
    /// </summary>
    private static string NextSubscriptionReference(IEnumerable<MaxioSubscription> subscriptions, string customerReference, SubscriptionPlan plan)
    {
        var prefix = $"{customerReference}:{plan.Handle}:";
        var last = subscriptions
            .Select(s => s.Reference)
            .Where(r => r is not null && r.StartsWith(prefix, StringComparison.Ordinal))
            .Select(r => int.TryParse(r!.AsSpan(prefix.Length), out var sequence) ? sequence : 0)
            .DefaultIfEmpty()
            .Max();
        return $"{prefix}{last + 1}";
    }

    private static CustomerSubscription ToCustomerSubscription(MaxioSubscription subscription)
    {
        var cancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false;

        // Maxio keeps reporting a next assessment date for subscriptions that will not be billed again.
        var willBeBilled = !cancelAtEndOfPeriod && subscription.State != "on_hold" && !_endedStates.Contains(subscription.State);

        return new CustomerSubscription(
            subscription.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            subscription.State,
            willBeBilled ? subscription.NextAssessmentAt : null,
            subscription.CurrentPeriodEndsAt,
            cancelAtEndOfPeriod);
    }

    private static decimal ToAmount(long cents) => cents / 100m;
}
