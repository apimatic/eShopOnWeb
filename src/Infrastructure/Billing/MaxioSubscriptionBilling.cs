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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionBilling(MaxioClient client, IOptions<MaxioOptions> options) : ISubscriptionBilling
{
    private readonly string _family = options.Value.ProductFamilyHandle;
    // Fixed stripes bound memory while serializing the lookup/create sequence per shopper.
    // Maxio's unique references and uniqueness tokens also protect across processes.
    private static readonly SemaphoreSlim[] _signupLocks = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        for (var page = 1; ; page++)
        {
            var results = await client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", ct);
            foreach (var entry in results)
            {
                var product = entry?.Product ?? throw InvalidResponse();
                if (product.ArchivedAt is null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle)
                    && product.ProductFamily?.Handle == _family)
                    plans.Add(product.ToPlan());
            }
            if (results.Length < pageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), ct);
        return customer is null ? [] : await ListForCustomerAsync(customer, ct);
    }

    public async Task<(Subscription Subscription, bool Created)> SubscribeAsync(string userId, string email,
        string productHandle, CancellationToken ct)
    {
        var gate = _signupLocks[(uint)userId.GetHashCode() % _signupLocks.Length];
        await gate.WaitAsync(ct);
        try
        {
            var plans = await ListPlansAsync(ct);
            if (!plans.Any(p => p.ProductHandle == productHandle))
                throw new BillingException(BillingFailure.PlanUnavailable);

            var reference = CustomerReference(userId);
            var customer = await FindCustomerAsync(reference, ct);
            var newCustomer = false;
            if (customer is null)
            {
                // Identity has no given/family names. Use a neutral label, never parse names from email.
                var created = await client.CreateAsync("customers.json", new
                {
                    customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
                    uniqueness_token = Token(reference)
                }, () => LookupCustomerAsync(reference, ct), ct);
                customer = VerifyCustomer(created.Result.Customer, reference);
                newCustomer = created.Created;
            }
            if (!newCustomer)
            {
                var existing = (await ListForCustomerAsync(customer, ct))
                    .FirstOrDefault(s => s.Plan.ProductHandle == productHandle);
                if (existing is not null) return (existing, false);
            }

            var token = Token($"{reference}:{_family}:{productHandle}");
            var (result, enrolled) = await client.CreateAsync("subscriptions.json", new
            {
                subscription = new
                {
                    customer_reference = reference,
                    product_handle = productHandle,
                    reference = token,
                    payment_collection_method = "remittance"
                },
                uniqueness_token = token
            }, () => client.LookupAsync<SubscriptionResponse>($"subscriptions/lookup.json?reference={token}", ct), ct);

            var subscription = ToSubscription(result, customer);
            if (subscription.Plan.ProductHandle != productHandle) throw InvalidResponse();
            return (subscription, enrolled);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";
    private static string Token(string key) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)).ToString();

    private Task<CustomerResponse?> LookupCustomerAsync(string reference, CancellationToken ct) =>
        client.LookupAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await LookupCustomerAsync(reference, ct);
        return result is null ? null : VerifyCustomer(result.Customer, reference);
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private async Task<List<Subscription>> ListForCustomerAsync(Customer customer, CancellationToken ct)
    {
        var results = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<Subscription>();
        foreach (var entry in results)
        {
            var item = entry?.Subscription ?? throw InvalidResponse();
            if (item.Product?.ProductFamily?.Handle == _family)
                subscriptions.Add(ToSubscription(entry, customer));
        }
        return subscriptions;
    }

    private Subscription ToSubscription(SubscriptionResponse entry, Customer customer)
    {
        var item = entry.Subscription ?? throw InvalidResponse();
        if (item.Customer != customer || item.Product?.ProductFamily?.Handle != _family || item.Id <= 0 ||
            string.IsNullOrWhiteSpace(item.State) || string.IsNullOrWhiteSpace(item.Currency))
            throw InvalidResponse();

        return new Subscription(item.Id, item.Product.ToPlan(item.ProductPriceInCents), item.Currency,
            item.State, item.NextAssessmentAt);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private record CustomerResponse(Customer? Customer);
    private record Customer(long Id, string? Reference);
    private record ProductResponse(Product? Product);
    private record ProductFamily(string? Handle);
    private record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily)
    {
        public SubscriptionPlan ToPlan(long? subscribedPrice = null)
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || Interval <= 0 ||
                string.IsNullOrWhiteSpace(IntervalUnit)) throw InvalidResponse();
            return new SubscriptionPlan(Handle, Name, subscribedPrice ?? PriceInCents ?? throw InvalidResponse(),
                Interval, IntervalUnit);
        }
    }
    private record SubscriptionResponse(MaxioSubscription? Subscription);
    private record MaxioSubscription(long Id, Customer? Customer, Product? Product, long? ProductPriceInCents,
        string? Currency, string? State, DateTimeOffset? NextAssessmentAt);
}
