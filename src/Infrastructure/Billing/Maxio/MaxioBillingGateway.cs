using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> backed by Maxio Advanced Billing.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // Maximum allowed by the API.
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);

    private readonly MaxioApiClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly IMemoryCache _cache;

    public MaxioBillingGateway(MaxioApiClient client, IOptions<MaxioSettings> settings, IMemoryCache cache)
    {
        _client = client;
        _settings = settings;
        _cache = cache;
    }

    // listProductsForProductFamily
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        _settings.Value.EnsureConfigured();
        var family = Uri.EscapeDataString(_settings.Value.ProductFamilyHandle!);
        var site = await GetSiteAsync(cancellationToken);

        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var batch = await _client.GetAsync<List<ProductResponse>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken);
            products.AddRange(batch.Where(r => r.Product is not null).Select(r => r.Product!));
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                p.PriceInCents ?? 0,
                site.Currency ?? string.Empty,
                p.Interval ?? 1,
                p.IntervalUnit ?? "month",
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.PriceInCents)
            .ToList();
    }

    // readCustomerByReference
    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await _client.FindAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response?.Customer is { } customer ? new BillingCustomer(customer.Id, customer.Reference) : null;
    }

    // createCustomer
    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        var response = await _client.PostAsync<CustomerResponse>("customers.json",
            new CreateCustomerRequest(new CreateCustomer(
                customer.FirstName, customer.LastName, customer.Email, customer.Reference)),
            cancellationToken);

        var created = response.Customer
            ?? throw new BillingUnavailableException("Maxio did not return the created customer.");
        return new BillingCustomer(created.Id, created.Reference);
    }

    // listCustomerSubscriptions
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var response = await _client.GetAsync<List<SubscriptionResponse>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);
        return response.Where(r => r.Subscription is not null).Select(r => Map(r.Subscription!)).ToList();
    }

    // findSubscription
    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        var response = await _client.FindAsync<SubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response?.Subscription is { } subscription ? Map(subscription) : null;
    }

    // createSubscription
    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan,
        string reference, CancellationToken cancellationToken = default)
    {
        // This integration never captures card details. A plan that doesn't need them is billed by
        // invoice, because automatic collection rejects a paid signup with no payment method. The
        // spec names that method differently on the two billing architectures.
        // A plan that does need them keeps the site default, and any refusal from Maxio is passed on.
        string? collectionMethod = null;
        if (!plan.RequiresPaymentMethod)
        {
            var site = await GetSiteAsync(cancellationToken);
            collectionMethod = site.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";
        }

        var response = await _client.PostAsync<SubscriptionResponse>("subscriptions.json",
            new CreateSubscriptionRequest(new CreateSubscription(plan.Handle, customerId, reference, collectionMethod)),
            cancellationToken);

        return response.Subscription is { } subscription
            ? Map(subscription)
            : throw new BillingUnavailableException("Maxio did not return the created subscription.");
    }

    // readSite
    private async Task<Site> GetSiteAsync(CancellationToken cancellationToken)
    {
        _settings.Value.EnsureConfigured();
        var key = $"maxio:site:{_settings.Value.ResolveBaseUrl()}";
        if (_cache.TryGetValue(key, out Site? cached) && cached is not null)
        {
            return cached;
        }

        var response = await _client.GetAsync<SiteResponse>("site.json", cancellationToken);
        var site = response.Site ?? throw new BillingUnavailableException("Maxio did not return the site.");
        _cache.Set(key, site, SiteCacheDuration);
        return site;
    }

    private static CustomerSubscription Map(Subscription subscription) => new()
    {
        Id = subscription.Id,
        CustomerId = subscription.Customer?.Id,
        Reference = subscription.Reference,
        State = subscription.State ?? "unknown",
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        CreatedAt = subscription.CreatedAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod
    };
}
