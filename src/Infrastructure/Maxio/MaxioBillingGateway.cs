using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over Maxio Advanced Billing. Plans are the products of the
/// configured product family; everything is addressed by handle or reference, never by a
/// configured numeric id.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;

    private readonly MaxioApiClient _client;
    private readonly MaxioOptions _options;

    public MaxioBillingGateway(MaxioApiClient client, IOptions<MaxioOptions> options)
    {
        _client = client;
        _options = options.Value;
    }

    // GET /product_families/{product_family_id}/products.json
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.RequireProductFamilyHandle();
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var path = string.Create(CultureInfo.InvariantCulture,
                $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?page={page}&per_page={PageSize}");
            var products = await _client.GetOrDefaultAsync<List<MaxioProductResponse>>(path, cancellationToken)
                ?? throw new BillingConfigurationException($"Product family '{familyHandle}' does not exist in the billing system.");

            plans.AddRange(products
                .Select(r => r.Product)
                .Where(p => p is { ArchivedAt: null, Handle.Length: > 0 })
                .Select(p => new SubscriptionPlan(
                    p!.Id,
                    p.Handle!,
                    p.Name ?? p.Handle!,
                    p.Description,
                    p.PriceInCents ?? 0,
                    p.Interval ?? 1,
                    p.IntervalUnit ?? "month",
                    p.RequireCreditCard ?? false)));

            if (products.Count < PageSize)
            {
                return plans;
            }
        }
    }

    // GET /customers/lookup.json
    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        var response = await _client.GetOrDefaultAsync<MaxioCustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return response is null ? null : ToCustomer(response, reference);
    }

    // POST /customers.json
    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest(new MaxioCreateCustomer(
            customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var response = await _client.PostAsync<MaxioCustomerResponse>("customers.json", request, cancellationToken);

        return ToCustomer(response, customer.Reference);
    }

    // GET /customers/{customer_id}/subscriptions.json
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken = default)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"customers/{customerId}/subscriptions.json");
        var responses = await _client.GetAsync<List<MaxioSubscriptionResponse>>(path, cancellationToken);
        var familyHandle = _options.RequireProductFamilyHandle();

        return responses
            .Where(r => r.Subscription is not null)
            .Select(r => ToSubscription(r.Subscription!))
            // A site can sell more than these plans; leave other families' subscriptions out.
            .Where(s => s.ProductFamilyHandle is null
                || string.Equals(s.ProductFamilyHandle, familyHandle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // POST /subscriptions.json
    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        // No card is captured here. For a plan that does not require one, ask to be invoiced;
        // the default (automatic) collection would try to charge a card that does not exist.
        // A plan that does require one is left to the billing system to refuse.
        var collectionMethod = subscription.Plan.RequiresPaymentMethod
            ? null
            : await GetInvoiceCollectionMethodAsync(cancellationToken);

        var request = new MaxioCreateSubscriptionRequest(new MaxioCreateSubscription(
            subscription.Plan.Handle, subscription.CustomerId, subscription.Reference, collectionMethod));
        var response = await _client.PostAsync<MaxioSubscriptionResponse>("subscriptions.json", request, cancellationToken);

        return response.Subscription is null
            ? throw new BillingUnavailableException("The billing system returned no subscription.")
            : ToSubscription(response.Subscription);
    }

    // GET /site.json. The name of invoice billing depends on the site's invoicing architecture
    // (see Collection-Method.yaml).
    private async Task<string> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var response = await _client.GetAsync<MaxioSiteResponse>("site.json", cancellationToken);

        return response.Site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";
    }

    private static BillingCustomer ToCustomer(MaxioCustomerResponse response, string reference) =>
        response.Customer is null
            ? throw new BillingUnavailableException("The billing system returned no customer.")
            : new BillingCustomer(response.Customer.Id, response.Customer.Reference ?? reference);

    private static CustomerSubscription ToSubscription(MaxioSubscription s) => new(
        s.Id,
        s.State ?? "unknown",
        s.Reference,
        s.Product?.Handle,
        s.Product?.Name,
        s.Product?.ProductFamily?.Handle,
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit,
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CreatedAt,
        s.CancelAtEndOfPeriod ?? false,
        s.PaymentCollectionMethod);
}
