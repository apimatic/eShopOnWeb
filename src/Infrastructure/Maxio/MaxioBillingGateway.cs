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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maps the billing port to Maxio Advanced Billing: plans are the products of one product family.
/// </summary>
internal class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200;

    // Bill by invoice. Automatic collection is refused for customers without a card, and this application collects none.
    private const string PAYMENT_COLLECTION_METHOD = "remittance";

    private const string PLANS_CACHE_KEY = "maxio-plans";
    private const string CURRENCY_CACHE_KEY = "maxio-currency";
    private static readonly TimeSpan _plansCacheDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _currencyCacheDuration = TimeSpan.FromHours(1);

    private readonly MaxioClient _client;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;
    private readonly string _productFamilyHandle;

    public MaxioBillingGateway(MaxioClient client, IMemoryCache cache, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _cache = cache;
        _logger = logger;
        _productFamilyHandle = options.Value.ProductFamilyHandle;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(PLANS_CACHE_KEY, out IReadOnlyList<SubscriptionPlan>? cached))
        {
            return cached!;
        }

        var plans = await FetchPlansAsync(cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);
        plans = plans.Select(p => p with { Currency = currency }).OrderBy(p => p.Price).ToList();
        return _cache.Set(PLANS_CACHE_KEY, plans, _plansCacheDuration);
    }

    public async Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken = default)
    {
        var plans = await FetchPlansAsync(cancellationToken);
        return plans.FirstOrDefault(p => p.Handle == planHandle);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await _client.GetAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope is null ? null : new BillingCustomer(envelope.Customer.Id, reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest(
            new MaxioNewCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference),
            NewUniquenessToken());
        var envelope = await _client.CreateAsync<MaxioCreateCustomerRequest, MaxioCustomerEnvelope>(
            "customers.json", request, cancellationToken);
        return new BillingCustomer(envelope.Customer.Id, customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        // Unlike most lists, this one is not paginated.
        var envelopes = await _client.GetAsync<List<MaxioSubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);
        return envelopes is null
            ? Array.Empty<CustomerSubscription>()
            : envelopes.Select(e => ToSubscription(e.Subscription)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await _client.GetAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope is null ? null : ToSubscription(envelope.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest(
            new MaxioNewSubscription(planHandle, customerId, reference, PAYMENT_COLLECTION_METHOD),
            NewUniquenessToken());
        var envelope = await _client.CreateAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionEnvelope>(
            "subscriptions.json", request, cancellationToken);
        return ToSubscription(envelope.Subscription);
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> FetchPlansAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var envelopes = await _client.GetAsync<List<MaxioProductEnvelope>>(
                $"product_families/handle:{Uri.EscapeDataString(_productFamilyHandle)}/products.json?page={page}&per_page={PAGE_SIZE}",
                cancellationToken);
            if (envelopes is null)
            {
                _logger.LogError("Maxio has no product family with handle {ProductFamilyHandle}", _productFamilyHandle);
                throw new BillingUnavailableException("Subscription plans are not available.");
            }

            products.AddRange(envelopes.Select(e => e.Product));
            if (envelopes.Count < PAGE_SIZE)
            {
                break;
            }
        }

        // Handles are optional in Maxio, but without one there is no stable way to subscribe to the product.
        return products
            .Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null)
            .Select(ToPlan)
            .ToList();
    }

    // Products carry no currency; they are priced in the site's. Not knowing it is no reason to withhold the plans.
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CURRENCY_CACHE_KEY, out string? cached))
        {
            return cached;
        }

        try
        {
            var envelope = await _client.GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken);
            var currency = envelope?.Site.Currency;
            return currency is null ? null : _cache.Set(CURRENCY_CACHE_KEY, currency, _currencyCacheDuration);
        }
        catch (BillingUnavailableException ex)
        {
            _logger.LogWarning(ex, "Could not determine the currency of the Maxio site");
            return null;
        }
    }

    // Lets Maxio reject the request with a 409 should it ever be delivered twice.
    private static string NewUniquenessToken() => Guid.NewGuid().ToString();

    private static SubscriptionPlan ToPlan(MaxioProduct product) => new()
    {
        Handle = product.Handle!,
        Name = product.Name,
        Description = product.Description,
        Price = FromCents(product.PriceInCents),
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        SetupFee = product.InitialChargeInCents is > 0 ? FromCents(product.InitialChargeInCents.Value) : null,
        // The unit can be set without there being a trial.
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialInterval is null ? null : product.TrialIntervalUnit,
        TrialPrice = product.TrialInterval is null ? null : FromCents(product.TrialPriceInCents ?? 0),
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        State = subscription.State,
        CreatedAt = subscription.CreatedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CanceledAt = subscription.CanceledAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };

    private static decimal FromCents(long cents) => cents / 100m;
}
