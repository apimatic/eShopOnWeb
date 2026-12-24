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

public sealed class MaxioBilling(MaxioClient client, IOptions<MaxioOptions> options, MaxioLimits limits) : ISubscriptionBilling
{
    private readonly string _family = options.Value.ProductFamilyHandle;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        for (var page = 1; ; page++)
        {
            var products = await client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle) &&
                    product.ProductFamily?.Handle == _family)
                    plans.Add(product.ToPlan());
            }
            if (products.Length < pageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListAsync(string userId, CancellationToken ct)
    {
        var customer = await LookupCustomerAsync(CustomerReference(userId), ct);
        return customer == null ? Array.Empty<SubscriptionDetails>() : await ListForCustomerAsync(customer, ct);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var gate = limits.ForUser(userId);
        await gate.WaitAsync(ct);
        try
        {
            var plans = await ListPlansAsync(ct);
            if (!plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingError.InvalidPlan);

            var reference = CustomerReference(userId);
            var customer = await LookupCustomerAsync(reference, ct) ?? await CreateCustomerAsync(reference, email, ct);
            var existing = await FindAsync(customer, productHandle, ct);
            if (existing != null) return new Enrollment(existing, false);

            // The same intent has the same token on every instance, including after a lost response.
            var token = Token($"subscription:{customer.Id}:{productHandle}");
            SubscriptionResponse created;
            try
            {
                created = await client.PostAsync<SubscriptionResponse>("subscriptions.json", new
                {
                    subscription = new
                    {
                        customer_id = customer.Id,
                        product_handle = productHandle,
                        reference = token,
                        payment_collection_method = "remittance"
                    },
                    uniqueness_token = token
                }, ct);
            }
            catch (BillingException)
            {
                // A timeout or duplicate submission is not evidence that enrollment failed (or succeeded).
                var recovered = await FindAsync(customer, productHandle, ct);
                if (recovered != null) return new Enrollment(recovered, false);
                throw;
            }

            if (created.Subscription is not { Id: > 0 } result) throw InvalidResponse();
            var confirmed = await client.GetAsync<SubscriptionResponse>($"subscriptions/{result.Id}.json", ct);
            var subscription = confirmed.Subscription;
            if (subscription?.Id != result.Id || subscription.Product?.Handle != productHandle ||
                subscription.Product.ProductFamily?.Handle != _family) throw InvalidResponse();
            return new Enrollment(subscription.ToDetails(customer), true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer?> LookupCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await client.LookupAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
        return response?.ForReference(reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        try
        {
            // Identity has no personal name fields; use a neutral display name, not caller-supplied identity.
            var response = await client.PostAsync<CustomerResponse>("customers.json", new
            {
                customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
                uniqueness_token = Token($"customer:{reference}")
            }, ct);
            return response.ForReference(reference);
        }
        catch (BillingException)
        {
            var recovered = await LookupCustomerAsync(reference, ct);
            if (recovered != null) return recovered;
            throw;
        }
    }

    private async Task<SubscriptionDetails?> FindAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ListForCustomerAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle &&
            s.State is not ("expired" or "canceled" or "failed_to_create"));

    private async Task<IReadOnlyList<SubscriptionDetails>> ListForCustomerAsync(Customer customer, CancellationToken ct)
    {
        var items = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<SubscriptionDetails>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw InvalidResponse();
            // Maxio supports productless subscriptions. An incomplete product or wrong owner,
            // however, must not make an existing enrollment look absent before a write.
            if (subscription.Customer != customer) throw InvalidResponse();
            if (subscription.Product == null) continue;
            if (string.IsNullOrWhiteSpace(subscription.Product.ProductFamily?.Handle)) throw InvalidResponse();
            if (subscription.Product.ProductFamily.Handle == _family)
                subscriptions.Add(subscription.ToDetails(customer));
        }
        return subscriptions;
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";
    private static string Token(string intent) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(intent)));
    private static BillingException InvalidResponse() => new(BillingError.InvalidResponse);

    private record Customer(long Id, string Reference);
    private record CustomerResponse(Customer Customer)
    {
        public Customer ForReference(string reference) => Customer is { Id: > 0 } && Customer.Reference == reference
            ? Customer : throw InvalidResponse();
    }

    private record ProductResponse(Product Product);
    private record Family(string Handle);
    private record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        DateTimeOffset? ArchivedAt, Family? ProductFamily)
    {
        public SubscriptionPlan ToPlan(long? subscribedPrice = null)
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || Interval <= 0 ||
                string.IsNullOrWhiteSpace(IntervalUnit)) throw InvalidResponse();
            return new(Handle, Name, subscribedPrice ?? PriceInCents ?? throw InvalidResponse(), Interval, IntervalUnit);
        }
    }

    private record SubscriptionResponse(Subscription Subscription);
    private record Subscription(long Id, Customer Customer, Product? Product, string State, long? ProductPriceInCents,
        DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt, string? Currency)
    {
        public SubscriptionDetails ToDetails(Customer owner)
        {
            if (Id <= 0 || Customer != owner || Product == null || string.IsNullOrWhiteSpace(State)) throw InvalidResponse();
            return new(Id, Product.ToPlan(ProductPriceInCents), State, NextAssessmentAt ?? CurrentPeriodEndsAt, Currency);
        }
    }
}
