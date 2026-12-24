using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound lock memory independently of the number of shoppers. Maxio's unique references
    // are the cross-process guard; these gates avoid competing writes on a double-click.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await AvailableProductsAsync(cancellationToken);
        var site = await client.GetAsync<SiteResponse>("site.json", cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Site?.Currency)) throw InvalidResponse();

        return products.Select(p => new SubscriptionPlan(p.Handle, p.Name, p.PriceInCents!.Value,
            site.Site.Currency, p.Interval!.Value, p.IntervalUnit)).ToList();
    }

    private async Task<List<Product>> AvailableProductsAsync(CancellationToken token)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false";
            var rows = await client.GetAsync<ProductResponse[]>(path, token);
            foreach (var row in rows)
            {
                var p = row?.Product ?? throw InvalidResponse();
                if (p.ProductFamily?.Handle != client.FamilyHandle || p.ProductFamily.ArchivedAt != null ||
                    p.ArchivedAt != null || p.RequireCreditCard || p.RequireShippingAddress || string.IsNullOrWhiteSpace(p.Handle))
                    continue;
                if (p.PriceInCents is null or < 0 || p.Interval is null or <= 0 ||
                    string.IsNullOrWhiteSpace(p.IntervalUnit) || string.IsNullOrWhiteSpace(p.Name)) throw InvalidResponse();
                products.Add(p);
            }
            if (rows.Length < pageSize) return products;
        }
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Validate against the current family before creating anything, never against a caller-supplied ID or price.
            var products = await AvailableProductsAsync(cancellationToken);
            if (!products.Any(p => p.Handle == productHandle)) throw new BillingException(BillingFailure.PlanUnavailable);

            var customerRef = $"eshop-{userId}";
            var customer = await FindCustomerAsync(customerRef, cancellationToken);
            if (customer == null)
            {
                customer = await CreateCustomerAsync(customerRef, email, cancellationToken);
            }

            var existing = await FindPlanAsync(customer, productHandle, cancellationToken);
            if (existing != null) return new Enrollment(existing, false);

            var key = Encoding.UTF8.GetBytes($"{customerRef}\n{productHandle}");
            var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(key));
            var body = new
            {
                subscription = new
                {
                    customerId = customer.Id,
                    productHandle,
                    reference,
                    paymentCollectionMethod = "remittance"
                }
            };

            SubscriptionResponse response;
            try
            {
                response = await client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // A concurrent request may have won. Recover only a matching subscription for this customer.
                var winner = await FindPlanAsync(customer, productHandle, cancellationToken);
                if (winner == null) throw;
                return new Enrollment(winner, false);
            }

            var created = ToSubscription(response, customer);
            if (created?.ProductHandle != productHandle) throw InvalidResponse();
            return new Enrollment(created, true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync($"eshop-{userId}", cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await client.LookupAsync<CustomerResponse>(path, token);
        return response == null ? null : VerifyCustomer(response, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // Identity has no personal name fields. Use the account alias and a neutral label for Maxio's required names.
        var body = new { customer = new { firstName = email.Split('@')[0], lastName = "Shopper", email, reference } };
        try
        {
            return VerifyCustomer(await client.PostAsync<CustomerResponse>("customers.json", body, token), reference);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            var winner = await FindCustomerAsync(reference, token);
            if (winner == null) throw;
            return winner;
        }
    }

    private static Customer VerifyCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == reference ? customer : throw InvalidResponse();

    private async Task<Subscription?> FindPlanAsync(Customer customer, string handle, CancellationToken token) =>
        (await ReadSubscriptionsAsync(customer, token)).FirstOrDefault(s => s.ProductHandle == handle);

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken token)
    {
        var rows = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", token);
        return rows.Select(row => ToSubscription(row, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ToSubscription(SubscriptionResponse response, Customer customer)
    {
        var s = response?.Subscription ?? throw InvalidResponse();
        if (s.Customer?.Id != customer.Id || s.Customer.Reference != customer.Reference) throw InvalidResponse();
        if (s.Product?.ProductFamily?.Handle != client.FamilyHandle) return null;
        var price = s.ProductPriceInCents ?? s.Product.PriceInCents;
        if (s.Id <= 0 || price == null || string.IsNullOrWhiteSpace(s.State) || string.IsNullOrWhiteSpace(s.Currency) ||
            string.IsNullOrWhiteSpace(s.Product.Name) || string.IsNullOrWhiteSpace(s.Product.Handle)) throw InvalidResponse();
        return new Subscription(s.Id, s.Product.Handle, s.Product.Name, price.Value, s.Currency, s.State, s.NextAssessmentAt);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private record SiteResponse(Site Site);
    private record Site(string Currency);
    private record ProductResponse(Product Product);
    private record Product(string Handle, string Name, long? PriceInCents, int? Interval, string IntervalUnit,
        bool RequireCreditCard, bool RequireShippingAddress, DateTimeOffset? ArchivedAt, Family ProductFamily);
    private record Family(string Handle, DateTimeOffset? ArchivedAt);
    private record CustomerResponse(Customer Customer);
    private record Customer(long Id, string Reference);
    private record SubscriptionResponse(BillingSubscription Subscription);
    private record BillingSubscription(long Id, string State, string Currency, DateTimeOffset? NextAssessmentAt,
        long? ProductPriceInCents, Product? Product, Customer Customer);
}
