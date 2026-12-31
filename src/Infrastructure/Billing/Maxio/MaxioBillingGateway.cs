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
/// Maxio Advanced Billing as the billing system of record.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);

    private readonly MaxioApiClient _client;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;

    public MaxioBillingGateway(MaxioApiClient client, IMemoryCache cache, IOptions<MaxioSettings> settings)
    {
        _client = client;
        _cache = cache;
        _settings = settings.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        if (!_settings.IsConfigured)
        {
            throw new BillingNotConfiguredException();
        }

        var site = await GetSiteAsync(cancellationToken);
        var products = await _client.ListProductsForProductFamilyAsync(_settings.ProductFamilyHandle!, cancellationToken);

        // Plans are addressed by handle, so products without one cannot be offered.
        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                site.Currency, p.Interval, p.IntervalUnit ?? "month", p.RequireCreditCard))
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var customer = await _client.ReadCustomerByReferenceAsync(reference, cancellationToken);
        return customer is null ? null : new BillingCustomer(customer.Id, customer.Reference ?? reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _client.CreateCustomerAsync(
            new MaxioCreateCustomer(subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference),
            cancellationToken);
        return new BillingCustomer(customer.Id, customer.Reference ?? subscriber.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.Select(s => Map(s, customerId)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var subscription = await _client.FindSubscriptionAsync(reference, cancellationToken);
        return subscription is null ? null : Map(subscription, subscription.Customer?.Id ?? 0);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        // No payment method is captured here, so the subscription is billed by invoice. The name of that
        // collection method depends on the site's billing architecture (see the Collection-Method schema).
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var created = await _client.CreateSubscriptionAsync(
            new MaxioCreateSubscription(subscription.PlanHandle, subscription.CustomerId, subscription.Reference, collectionMethod),
            cancellationToken);
        return Map(created, subscription.CustomerId);
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        _settings.TryGetBaseAddress(out var baseAddress);
        var key = $"maxio-site:{baseAddress}";
        if (_cache.TryGetValue(key, out MaxioSite? site) && site is not null)
        {
            return site;
        }

        site = await _client.ReadSiteAsync(cancellationToken);
        _cache.Set(key, site, SiteCacheDuration);
        return site;
    }

    private static CustomerSubscription Map(MaxioSubscription s, int customerId)
    {
        var state = s.State ?? "unknown";
        var cancelAtEndOfPeriod = s.CancelAtEndOfPeriod ?? false;
        var willBillAgain = !SubscriptionStates.IsEnded(state) && !cancelAtEndOfPeriod;

        return new CustomerSubscription(
            s.Id,
            customerId,
            s.Product?.Handle,
            s.Product?.Name,
            s.ProductPriceInCents,
            s.Currency,
            s.Product?.Interval,
            s.Product?.IntervalUnit,
            state,
            willBillAgain ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            s.PaymentCollectionMethod,
            cancelAtEndOfPeriod,
            s.CreatedAt);
    }
}
