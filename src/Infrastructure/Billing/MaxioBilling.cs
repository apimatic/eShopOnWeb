using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling(MaxioClient client, MaxioConcurrency limits, bool sandboxOnly) : ISubscriptionBilling
{
    private record SiteResponse(Site Site);
    private record Site(string Currency, bool Test, bool RelationshipInvoicingEnabled);
    private record ProductResponse(Product Product);
    private record Family(string Handle, DateTimeOffset? ArchivedAt);
    private record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        DateTimeOffset? ArchivedAt, bool RequireCreditCard, Family ProductFamily);
    private record CustomerResponse(Customer Customer);
    private record Customer(long Id, string Reference);
    private record SubscriptionResponse(Signup Subscription);
    private record Signup(long Id, Product? Product, Customer Customer, string State, long? ProductPriceInCents,
        string Currency, DateTimeOffset? NextAssessmentAt);

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return await GetPlansAsync(site, cancellationToken);
    }

    private async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var site = (await client.SendAsync<SiteResponse>("site.json", ct)).Site;
        if (site == null || string.IsNullOrWhiteSpace(site.Currency)) throw InvalidResponse();
        if (sandboxOnly && !site.Test) throw new MaxioException(MaxioError.Unconfigured);
        return site;
    }

    private async Task<List<SubscriptionPlan>> GetPlansAsync(Site site, CancellationToken ct)
    {
        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(client.FamilyHandle)}/products.json";
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var results = await client.SendAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", ct);
            foreach (var result in results)
            {
                var product = result?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle != client.FamilyHandle || product.ProductFamily.ArchivedAt != null ||
                    product.ArchivedAt != null || product.RequireCreditCard || string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                plans.Add(Plan(product, site.Currency, product.PriceInCents));
            }
            if (results.Length < pageSize) return plans;
        }
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = limits.EnrollmentFor(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var site = await GetSiteAsync(cancellationToken);
            var plans = await GetPlansAsync(site, cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle)) return null;

            var reference = CustomerReference(userId);
            var customer = await LookupAsync(reference, cancellationToken);
            if (customer == null)
                customer = await CreateCustomerAsync(reference, email, cancellationToken);

            async Task<Subscription?> ExistingAsync() => (await ReadSubscriptionsAsync(customer, cancellationToken))
                .FirstOrDefault(s => s.Plan.Handle == productHandle && s.State is not ("canceled" or "expired" or "failed_to_create"));

            var existing = await ExistingAsync();
            if (existing != null) return new Enrollment(existing, false);

            // Maxio de-duplicates the same operation across processes for 60 minutes.
            // The customer-scoped read above also covers retries outside that window.
            var token = Token($"subscription:{reference}:{client.FamilyHandle}:{productHandle}");
            var request = new
            {
                subscription = new
                {
                    customer_reference = reference,
                    product_handle = productHandle,
                    reference = token,
                    payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
                },
                uniqueness_token = token
            };
            try
            {
                var result = await client.SendAsync<SubscriptionResponse>("subscriptions.json", cancellationToken, request);
                var created = ToSubscription(result.Subscription, customer);
                if (created?.Plan.Handle != productHandle) throw InvalidResponse();
                return new Enrollment(created, true);
            }
            catch (MaxioException ex) when (ShouldReconcile(ex))
            {
                // A lost response or conflict isn't evidence of failure OR success. Never replay a POST blindly.
                existing = await ExistingAsync();
                if (existing != null) return new Enrollment(existing, false);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await LookupAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    private async Task<Customer?> LookupAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (MaxioException ex) when (ex.Error == MaxioError.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no given/family name fields. Use the account alias, not caller-supplied identity data.
        var request = new
        {
            customer = new { reference, email, first_name = email.Split('@')[0], last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var result = await client.SendAsync<CustomerResponse>("customers.json", ct, request);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (MaxioException ex) when (ShouldReconcile(ex))
        {
            var customer = await LookupAsync(reference, ct);
            if (customer != null) return customer;
            throw;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        // The customer-specific resource returns all subscriptions, not a site-wide paged search.
        var results = await client.SendAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        return results.Select(r => ToSubscription(r?.Subscription, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ToSubscription(Signup? signup, Customer customer)
    {
        if (signup == null || signup.Id <= 0 || signup.Customer?.Id != customer.Id ||
            signup.Customer.Reference != customer.Reference || string.IsNullOrWhiteSpace(signup.State)) throw InvalidResponse();
        var product = signup.Product;
        if (product == null) return null; // Productless subscriptions are not plans.
        if (string.IsNullOrWhiteSpace(product.ProductFamily?.Handle)) throw InvalidResponse();
        if (product.ProductFamily.Handle != client.FamilyHandle) return null;
        var plan = Plan(product, signup.Currency, signup.ProductPriceInCents ?? product.PriceInCents);
        return new Subscription(signup.Id, plan, signup.State, signup.NextAssessmentAt);
    }

    private static SubscriptionPlan Plan(Product product, string currency, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) || price == null ||
            string.IsNullOrWhiteSpace(currency) || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw InvalidResponse();
        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }

    private static Customer ValidateCustomer(Customer customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private static string CustomerReference(string userId) => $"eshop-{userId}";
    private static string Token(string key) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)).ToString();
    private static bool ShouldReconcile(MaxioException ex) => ex.Error is MaxioError.Conflict or MaxioError.Rejected
        or MaxioError.Timeout or MaxioError.BadResponse;
    private static MaxioException InvalidResponse() => new(MaxioError.BadResponse);
}
