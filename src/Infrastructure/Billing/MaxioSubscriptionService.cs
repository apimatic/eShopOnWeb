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

public sealed class MaxioSubscriptionService(MaxioClient client) : ISubscriptionService
{
    // Bounded lock stripes serialize double clicks without retaining a lock for every shopper.
    // Maxio references and uniqueness tokens protect requests across processes.
    private readonly SemaphoreSlim[] _signups = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(client.Family)}/products.json";
        var currency = (await client.GetAsync<SiteResponse>("site.json", cancellationToken)).Site?.Currency;
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException();

        var plans = new List<SubscriptionPlan>();
        const int size = 200;
        for (var page = 1; ; page++)
        {
            var products = await client.GetAsync<ProductResponse[]>(
                $"{path}?include_archived=false&per_page={size}&page={page}", cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException();
                if (product.ArchivedAt == null && product.ProductFamily?.ArchivedAt == null &&
                    product.ProductFamily?.Handle == client.Family && !product.RequireCreditCard &&
                    !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product.ToPlan(currency));
            }
            if (products.Length < size) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await LookupAsync(userId, cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ListForCustomerAsync(customer, cancellationToken);
    }

    public async Task<Subscription> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = _signups[(uint)StringComparer.Ordinal.GetHashCode(userId) % _signups.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingError.UnknownPlan);

            var customer = await LookupAsync(userId, cancellationToken) ??
                await CreateCustomerAsync(userId, email, cancellationToken);
            var existing = await FindAsync(customer, productHandle, cancellationToken);
            if (existing != null) return existing;

            var reference = Token($"subscription:{userId}:{productHandle}");
            var request = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = "remittance",
                    reference
                },
                uniqueness_token = reference
            };
            try
            {
                var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", request, cancellationToken);
                var subscription = result.Subscription ?? throw new BillingException();
                if (subscription.Product?.Handle != productHandle) throw new BillingException();
                return ToSubscription(subscription, customer);
            }
            catch (BillingException)
            {
                // A timeout or duplicate submission is not proof of failure. Never replay a write here.
                var confirmed = await FindAsync(customer, productHandle, cancellationToken);
                if (confirmed != null) return confirmed;
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string Token(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private async Task<Customer?> LookupAsync(string userId, CancellationToken ct)
    {
        var result = await client.LookupAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(userId)}", ct);
        return result == null ? null : VerifyCustomer(result.Customer, userId);
    }

    private static Customer VerifyCustomer(Customer? customer, string userId) =>
        customer is { Id: > 0 } && customer.Reference == userId ? customer : throw new BillingException();

    private async Task<Customer> CreateCustomerAsync(string userId, string email, CancellationToken ct)
    {
        // Identity has no given/family name fields. Use an account label, not caller-supplied PII.
        var request = new
        {
            customer = new { first_name = "eShop", last_name = "Shopper", email, reference = userId },
            uniqueness_token = Token($"customer:{userId}")
        };
        try
        {
            var result = await client.PostAsync<CustomerResponse>("customers.json", request, ct);
            return VerifyCustomer(result.Customer, userId);
        }
        catch (BillingException)
        {
            var existing = await LookupAsync(userId, ct);
            if (existing != null) return existing;
            throw;
        }
    }

    private async Task<Subscription?> FindAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ListForCustomerAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<IReadOnlyList<Subscription>> ListForCustomerAsync(Customer customer, CancellationToken ct)
    {
        var results = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<Subscription>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw new BillingException();
            // A customer can also have component-only subscriptions or products from other families.
            if (subscription.Product == null) continue;
            var family = subscription.Product.ProductFamily?.Handle;
            if (string.IsNullOrWhiteSpace(family)) throw new BillingException();
            if (family == client.Family) subscriptions.Add(ToSubscription(subscription, customer));
        }
        return subscriptions;
    }

    private Subscription ToSubscription(Enrollment value, Customer owner)
    {
        if (value.Id <= 0 || value.Customer?.Id != owner.Id || value.Customer.Reference != owner.Reference ||
            value.Product?.ProductFamily?.Handle != client.Family || string.IsNullOrWhiteSpace(value.State) ||
            string.IsNullOrWhiteSpace(value.Currency)) throw new BillingException();

        return new Subscription(value.Id, value.Product.ToPlan(value.Currency, value.ProductPriceInCents),
            value.State, value.CurrentPeriodEndsAt ?? value.NextAssessmentAt);
    }

    private record SiteResponse(Site? Site);
    private record Site(string? Currency);
    private record CustomerResponse(Customer? Customer);
    private record Customer(long Id, string? Reference);
    private record SubscriptionResponse(Enrollment? Subscription);
    private record Enrollment(long Id, string? State, string? Currency, long? ProductPriceInCents, Customer? Customer,
        Product? Product, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt);
    private record ProductResponse(Product? Product);
    private record Family(string? Handle, DateTimeOffset? ArchivedAt);
    private record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        DateTimeOffset? ArchivedAt, bool RequireCreditCard, Family? ProductFamily)
    {
        public SubscriptionPlan ToPlan(string currency, long? subscribedPrice = null)
        {
            var price = subscribedPrice ?? PriceInCents;
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price is null or < 0 ||
                Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit)) throw new BillingException();
            return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
        }
    }
}
