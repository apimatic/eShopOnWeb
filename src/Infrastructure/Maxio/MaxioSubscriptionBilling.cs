using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBilling(MaxioClient client, IOptions<MaxioOptions> options) : ISubscriptionBilling
{
    private readonly string _familyHandle = options.Value.ProductFamilyHandle!;

    // Bound memory while serializing clicks for the same shopper in this process.
    // Maxio's unique customer reference and uniqueness_token protect across hosts.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await AvailableProductsAsync(cancellationToken);
        var site = await ReadSiteAsync(cancellationToken);
        return products.Select(p => p.ToPlan(site.Currency)).ToArray();
    }

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var response = await client.GetAsync<SiteResponse>("site.json", ct);
        return response.Site ?? throw new SubscriptionBillingException(BillingFailure.InvalidResponse);
    }

    private async Task<List<Product>> AvailableProductsAsync(CancellationToken ct)
    {
        var families = await client.GetAsync<FamilyResponse[]>("product_families.json", ct);
        var family = families.Select(f => f?.ProductFamily)
            .FirstOrDefault(f => f != null && f.Handle == _familyHandle && f.ArchivedAt == null);
        if (family is null || family.Id <= 0)
        {
            throw new SubscriptionBillingException(BillingFailure.Unavailable);
        }

        const int pageSize = 200;
        var products = new List<Product>();
        for (int page = 1; ; page++)
        {
            var path = $"product_families/{family.Id}/products.json?page={page}&per_page={pageSize}";
            var batch = await client.GetAsync<ProductResponse[]>(path, ct);
            products.AddRange(batch.Select(r => r?.Product).OfType<Product>().Where(p =>
                p.ProductFamily?.Handle == _familyHandle && p.ArchivedAt == null && !p.RequireCreditCard &&
                !string.IsNullOrWhiteSpace(p.Handle)));
            if (batch.Length < pageSize)
            {
                return products;
            }
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(reference) % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var products = await AvailableProductsAsync(cancellationToken);
            if (!products.Any(p => p.Handle == productHandle))
            {
                throw new SubscriptionBillingException(BillingFailure.PlanUnavailable);
            }

            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);
            var existing = await FindSubscriptionAsync(customer, productHandle, cancellationToken);
            if (existing != null)
            {
                return new(existing, false);
            }

            // A positive balance still requires payment on an automatic-collection site,
            // even when the product itself does not require a card.
            var site = await ReadSiteAsync(cancellationToken);
            var collection = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            var token = Token($"subscription:{reference}:{productHandle}");
            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = collection,
                    reference = token
                },
                uniqueness_token = token
            };

            try
            {
                var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var subscription = result.Subscription;
                if (subscription?.Customer?.Id != customer.Id || subscription.Product?.Handle != productHandle ||
                    subscription.Product.ProductFamily?.Handle != _familyHandle)
                {
                    throw new SubscriptionBillingException(BillingFailure.InvalidResponse);
                }

                return new(subscription.ToSubscription(), true);
            }
            catch (SubscriptionBillingException ex) when (ex.Failure is BillingFailure.InProgress or BillingFailure.Rejected)
            {
                // Another node may have enrolled the customer. A conflict alone does not prove success.
                var saved = await FindSubscriptionAsync(customer, productHandle, cancellationToken);
                if (saved == null)
                {
                    throw;
                }
                return new(saved, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await client.FindCustomerAsync(reference, ct);
        return result == null ? null : VerifyCustomer(result.Customer, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // ApplicationUser has no personal name fields. Use a neutral display name for required fields.
        var body = new
        {
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var result = await client.PostAsync<CustomerResponse>("customers.json", body, ct);
            return VerifyCustomer(result.Customer, reference);
        }
        catch (SubscriptionBillingException ex) when (ex.Failure is BillingFailure.InProgress or BillingFailure.Rejected)
        {
            var saved = await FindCustomerAsync(reference, ct);
            if (saved == null)
            {
                throw;
            }
            return saved;
        }
    }

    private static Customer VerifyCustomer(Customer customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new SubscriptionBillingException(BillingFailure.InvalidResponse);

    private async Task<Subscription?> FindSubscriptionAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ReadSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<Subscription[]> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var records = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        // Never treat an incomplete or misrouted account response as permission to create.
        if (records.Any(r => r?.Subscription?.Customer?.Id != customer.Id ||
            (r.Subscription.Product is Product product && string.IsNullOrWhiteSpace(product.ProductFamily?.Handle))))
        {
            throw new SubscriptionBillingException(BillingFailure.InvalidResponse);
        }
        return records.Select(r => r.Subscription)
            .Where(s => s.Product?.ProductFamily.Handle == _familyHandle &&
                !string.IsNullOrWhiteSpace(s.Product.Handle))
            .Select(s => s.ToSubscription()).ToArray();
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
