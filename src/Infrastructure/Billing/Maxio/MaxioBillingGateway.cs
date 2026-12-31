using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> backed by Maxio Advanced Billing.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;

    // No card is captured at signup. With "automatic" collection Maxio refuses a priced signup without a
    // payment method on file; "remittance" bills the customer by invoice instead.
    private const string PaymentCollectionMethod = "remittance";

    private readonly MaxioApiClient _client;
    private readonly MaxioSettings _settings;

    public MaxioBillingGateway(MaxioApiClient client, IOptions<MaxioSettings> settings)
    {
        _client = client;
        _settings = settings.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        // listProductsForProductFamily accepts the family id or its handle prefixed with "handle:".
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle ?? string.Empty);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var products = await _client.GetAsync<List<ProductResponse>>(
                    $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingException(BillingFailure.Misconfigured,
                    "The configured product family does not exist in the billing service.");

            plans.AddRange(products
                .Select(r => r.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p!.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                    p.Interval, p.IntervalUnit ?? string.Empty, p.RequireCreditCard)));

            if (products.Count < PageSize)
            {
                return plans;
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await _client.GetAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return response is null ? null : ToCustomer(response, reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Shopper shopper, CancellationToken cancellationToken = default)
    {
        var response = await _client.PostAsync<CustomerResponse>("customers.json",
            new CreateCustomerRequest(new CreateCustomer(shopper.FirstName, shopper.LastName, shopper.Email,
                shopper.Reference)),
            cancellationToken);

        return ToCustomer(response, shopper.Reference);
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken = default)
    {
        var responses = await _client.GetAsync<List<SubscriptionResponse>>(
                $"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw new BillingException(BillingFailure.Unavailable, "The billing customer could not be read.");

        return responses.Select(ToSubscription).ToList();
    }

    public async Task<ShopperSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        var response = await _client.GetAsync<SubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return response is null ? null : ToSubscription(response);
    }

    public async Task<ShopperSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        var response = await _client.PostAsync<SubscriptionResponse>("subscriptions.json",
            new CreateSubscriptionRequest(new CreateSubscription(subscription.PlanHandle, subscription.CustomerId,
                subscription.Reference, PaymentCollectionMethod)),
            cancellationToken);

        return ToSubscription(response);
    }

    private static BillingCustomer ToCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer
            ? new BillingCustomer(customer.Id, customer.Reference ?? reference)
            : throw UnexpectedResponse();

    private static ShopperSubscription ToSubscription(SubscriptionResponse response)
    {
        var subscription = response.Subscription;
        if (subscription is not { Id: > 0, State: not null })
        {
            throw UnexpectedResponse();
        }

        var result = new ShopperSubscription(
            subscription.Id,
            subscription.Reference,
            subscription.Customer?.Id ?? 0,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            subscription.State,
            subscription.NextAssessmentAt,
            subscription.CreatedAt,
            subscription.CancelAtEndOfPeriod ?? false,
            subscription.PaymentCollectionMethod);

        // Maxio may keep the last assessment date on an ended subscription; nothing more will be billed.
        return result.IsEnded ? result with { NextBillingAt = null } : result;
    }

    private static BillingException UnexpectedResponse() =>
        new(BillingFailure.Unavailable, "The billing service returned an incomplete response.");
}
