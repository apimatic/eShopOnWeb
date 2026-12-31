using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription billing with Maxio as the system of record; nothing is stored locally.
/// </summary>
/// <remarks>
/// Idempotency rests on Maxio enforcing that customer and subscription <c>reference</c> values are
/// unique. Both are derived from the user (and plan), so repeated or concurrent signups, on any number
/// of app instances, compete for the same reference: one wins, the rest read the winner's record back.
/// </remarks>
internal class MaxioSubscriptionService : ISubscriptionService
{
    private const string CatalogCacheKey = "maxio-catalog";
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromMinutes(1);

    private const int MaxLookups = 8;
    private static readonly TimeSpan LookupInterval = TimeSpan.FromMilliseconds(500);

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioClient client,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
        (await GetCatalogAsync(cancellationToken)).Plans;

    public async Task<IReadOnlyList<PlanSubscription>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<PlanSubscription>();
        }

        var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Select(ToPlanSubscription).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        // Checked against our own catalog so that products of other families on the site can't be bought.
        var catalog = await GetCatalogAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingRejectedException($"The plan '{plan.Name}' requires a payment method, which can't be provided here.");
        }

        var customer = await GetOrCreateCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var current = subscriptions.FirstOrDefault(s => s.Product?.Handle == plan.Handle && !s.HasEnded);
        if (current is { IsPending: true, Reference: not null })
        {
            current = await FindSubscriptionAsync(current.Reference, mayAppearLater: false, cancellationToken) ?? current;
        }

        if (current is not null)
        {
            return new SubscribeResult(ToPlanSubscription(current), Created: false);
        }

        var reference = NextSubscriptionReference(subscriber, plan, subscriptions);
        var (subscription, created) = await CreateSubscriptionAsync(
            new MaxioNewSubscription(plan.Handle, customer.Id, reference, catalog.CollectionMethod), cancellationToken);
        if (created)
        {
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerId}",
                subscription.Id, plan.Handle, customer.Id);
        }

        return new SubscribeResult(ToPlanSubscription(subscription), created);
    }

    private async Task<Catalog> GetCatalogAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CatalogCacheKey, out Catalog? cached) && cached is not null)
        {
            return cached;
        }

        var siteTask = _client.GetSiteAsync(cancellationToken);
        var productsTask = _client.ListProductsAsync(_options.ProductFamilyHandle!, cancellationToken);
        await Task.WhenAll(siteTask, productsTask);
        var site = await siteTask;

        var plans = (await productsTask)
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .Select(p => ToPlan(p, site.Currency))
            .ToList();

        // No card is captured at signup, and Maxio refuses "automatic" collection without one, so
        // subscriptions are billed by invoice. The name of that method depends on the site's invoicing
        // architecture: https://developers.maxio.com/http/advanced-billing-api/models/enumerations/collection-method
        var collectionMethod = site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";

        return _cache.Set(CatalogCacheKey, new Catalog(plans, collectionMethod), CatalogCacheDuration);
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber);
        var customer = await _client.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            // Maxio requires a first and last name, which eShopOnWeb accounts don't have.
            return await _client.CreateCustomerAsync(
                new MaxioNewCustomer(subscriber.UserName.Split('@')[0], "Shopper", subscriber.Email, reference), cancellationToken);
        }
        catch (Exception ex) when (ex is BillingRejectedException or MaxioOutcomeUnknownException)
        {
            // A concurrent request may have taken the reference, or this one may have succeeded unheard.
            customer = await _client.FindCustomerAsync(reference, cancellationToken);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    private async Task<(MaxioSubscription Subscription, bool Created)> CreateSubscriptionAsync(MaxioNewSubscription request, CancellationToken cancellationToken)
    {
        const int maxAttempts = 2;
        var uniquenessToken = Guid.NewGuid().ToString();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return (await _client.CreateSubscriptionAsync(request, uniquenessToken, cancellationToken), true);
            }
            catch (BillingRejectedException)
            {
                // Refused either because a concurrent request already took the reference, or on its merits.
                var existing = await FindSubscriptionAsync(request.Reference, mayAppearLater: false, cancellationToken);
                if (existing is null)
                {
                    throw;
                }

                return (existing, false);
            }
            catch (MaxioOutcomeUnknownException)
            {
                var existing = await FindSubscriptionAsync(request.Reference, mayAppearLater: true, cancellationToken);
                if (existing is not null)
                {
                    return (existing, false);
                }

                // Safe to resend: the token and the reference each prevent a second subscription.
                if (attempt == maxAttempts)
                {
                    throw;
                }
            }
        }
    }

    /// <summary>Reads a subscription by reference, allowing an in-flight signup a few seconds to settle.</summary>
    private async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, bool mayAppearLater, CancellationToken cancellationToken)
    {
        for (var lookup = 1; ; lookup++)
        {
            var subscription = await _client.FindSubscriptionAsync(reference, cancellationToken);
            var settled = subscription is null ? !mayAppearLater : !subscription.IsPending;
            if (settled || lookup == MaxLookups)
            {
                return subscription;
            }

            await Task.Delay(LookupInterval, cancellationToken);
        }
    }

    // References are hashed because they end up in URLs and logs and are limited to 255 characters.
    // The user name is lower-cased since Identity treats names that differ only in case as the same user.
    private static string CustomerReference(Subscriber subscriber) => $"eshop-{Hash(subscriber.UserName.ToLowerInvariant())}";

    /// <summary>
    /// An ended subscription keeps its reference, so each re-subscription needs the next free one.
    /// Concurrent requests see the same history and therefore pick the same number.
    /// </summary>
    private static string NextSubscriptionReference(Subscriber subscriber, SubscriptionPlan plan, IReadOnlyList<MaxioSubscription> history)
    {
        var prefix = $"eshop-{Hash($"{subscriber.UserName.ToLowerInvariant()}\n{plan.Handle}")}";
        var taken = history.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var number = 1;
        while (taken.Contains($"{prefix}-{number}"))
        {
            number++;
        }

        return $"{prefix}-{number}";
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)), 0, 16).ToLowerInvariant();

    private static SubscriptionPlan ToPlan(MaxioProduct product, string currency) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        Price = FromCents(product.PriceInCents) ?? 0,
        Currency = currency,
        Interval = product.Interval ?? 1,
        IntervalUnit = product.IntervalUnit,
        SetupFee = FromCents(product.InitialChargeInCents),
        TrialPrice = FromCents(product.TrialPriceInCents),
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard ?? false
    };

    private static PlanSubscription ToPlanSubscription(MaxioSubscription subscription)
    {
        // Maxio keeps reporting an assessment date for subscriptions that will not be billed again.
        var willBeBilled = !subscription.HasEnded && subscription.CancelAtEndOfPeriod != true;

        return new PlanSubscription
        {
            Id = subscription.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            Price = FromCents(subscription.ProductPriceInCents) ?? 0,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            State = subscription.State,
            NextBillingDate = willBeBilled ? (subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt)?.ToUniversalTime() : null,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
            CreatedAt = subscription.CreatedAt?.ToUniversalTime(),
            CanceledAt = subscription.CanceledAt?.ToUniversalTime(),
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            OutstandingBalance = FromCents(subscription.BalanceInCents) ?? 0
        };
    }

    private static decimal? FromCents(long? cents) => cents / 100m;

    private record Catalog(IReadOnlyList<SubscriptionPlan> Plans, string CollectionMethod);
}
