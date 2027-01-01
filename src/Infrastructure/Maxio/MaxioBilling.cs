using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling(MaxioClient client, IOptions<MaxioOptions> options, MaxioConcurrency concurrency)
    : ISubscriptionBilling
{
    private readonly string _family = options.Value.ProductFamilyHandle ?? "";

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await client.GetAsync<SiteResponse>("site.json", cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Site?.Currency)) throw new MaxioException();

        var plans = new List<SubscriptionPlan>();
        await foreach (var product in ProductsAsync(cancellationToken))
            plans.Add(product.ToPlan(site.Site.Currency));

        return plans;
    }

    private async IAsyncEnumerable<Product> ProductsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        for (var page = 1; ; page++)
        {
            var items = await client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", ct);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw new MaxioException();
                if (product.ProductFamily?.Handle == _family && product.ArchivedAt is null
                    && product.RequireCreditCard == false && !string.IsNullOrWhiteSpace(product.Handle))
                    yield return product;
            }

            if (items.Length < pageSize) yield break;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer is null ? [] : await ListAsync(customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var gate = concurrency.ForShopper(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            await foreach (var product in ProductsAsync(cancellationToken))
            {
                if (product.Handle != productHandle) continue;

                product.ValidatePricing();
                var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
                return await EnrollAsync(customer, productHandle, cancellationToken);
            }

            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.GetAsync<CustomerResponse>(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
            return result.ForReference(reference);
        }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing is not null) return existing;

        try
        {
            // Identity has email but no given/family name fields.
            var result = await client.PostAsync<CustomerResponse>("customers.json", new
            {
                customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
                uniqueness_token = Token($"customer:{reference}")
            }, ct);
            return result.ForReference(reference);
        }
        catch (MaxioException ex) when (ShouldReconcile(ex))
        {
            var recovered = await FindCustomerAsync(reference, ct);
            if (recovered is null) throw;
            return recovered;
        }
    }

    private async Task<Enrollment> EnrollAsync(Customer customer, string handle, CancellationToken ct)
    {
        async Task<SubscriptionDetails?> FindAsync() =>
            (await ListAsync(customer, ct)).FirstOrDefault(s => s.Plan.ProductHandle == handle);

        var existing = await FindAsync();
        if (existing is not null) return new Enrollment(existing, false);

        try
        {
            var token = Token($"subscription:{customer.Reference}:{handle}");
            var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = handle,
                    reference = token,
                    payment_collection_method = "remittance"
                },
                uniqueness_token = token
            }, ct);
            var subscription = result.Subscription?.ForCustomer(customer, _family);
            if (subscription?.Plan.ProductHandle != handle) throw new MaxioException();
            return new Enrollment(subscription, true);
        }
        catch (MaxioException ex) when (ShouldReconcile(ex))
        {
            // A timeout or duplicate response doesn't tell us whether Maxio committed the write.
            var recovered = await FindAsync();
            if (recovered is null) throw;
            return new Enrollment(recovered, false);
        }
    }

    private async Task<List<SubscriptionDetails>> ListAsync(Customer customer, CancellationToken ct)
    {
        var items = await client.GetAsync<SubscriptionResponse[]>(
            $"customers/{customer.Id}/subscriptions.json", ct);
        var results = new List<SubscriptionDetails>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw new MaxioException();
            if (subscription.ForCustomer(customer, _family) is { } details)
                results.Add(details);
        }

        return results;
    }

    private static bool ShouldReconcile(MaxioException ex) =>
        ex.Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestTimeout
            or >= HttpStatusCode.InternalServerError;

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    // Stable across processes and retries within Maxio's duplicate-prevention window.
    private static Guid Token(string operation) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(operation)).AsSpan(0, 16));

    private record SiteResponse(Site? Site);
    private record Site(string? Currency);
    private record Customer(long Id, string? Reference);
    private record CustomerResponse(Customer? Customer)
    {
        public Customer ForReference(string reference) =>
            Customer is { Id: > 0 } && Customer.Reference == reference ? Customer : throw new MaxioException();
    }

    private record ProductResponse(Product? Product);
    private record Family(string? Handle);
    private record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        Family? ProductFamily, DateTimeOffset? ArchivedAt, bool? RequireCreditCard)
    {
        [MemberNotNull(nameof(Handle), nameof(Name), nameof(PriceInCents), nameof(IntervalUnit))]
        public void ValidatePricing()
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || PriceInCents is null
                || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
                throw new MaxioException();
        }

        public SubscriptionPlan ToPlan(string? currency)
        {
            ValidatePricing();
            if (string.IsNullOrWhiteSpace(currency)) throw new MaxioException();
            return new SubscriptionPlan(Handle, Name, PriceInCents.Value, currency, Interval, IntervalUnit);
        }
    }

    private record SubscriptionResponse(Subscription? Subscription);
    private record Subscription(long Id, Customer? Customer, Product? Product, string? Currency, string? State,
        DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt)
    {
        public SubscriptionDetails? ForCustomer(Customer owner, string family)
        {
            if (Customer != owner || Id <= 0 || string.IsNullOrWhiteSpace(State)) throw new MaxioException();
            if (Product?.ProductFamily?.Handle != family) return null;

            return new SubscriptionDetails(Id, Product.ToPlan(Currency), State, NextAssessmentAt ?? CurrentPeriodEndsAt);
        }
    }
}
