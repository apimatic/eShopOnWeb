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

public sealed class MaxioSubscriptionBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;
    private readonly MaxioConcurrency _limits;
    private readonly string _family;

    public MaxioSubscriptionBilling(MaxioClient client, MaxioConcurrency limits, IOptions<MaxioOptions> options)
    {
        _client = client;
        _limits = limits;
        _family = options.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        for (var page = 1; ; page++)
        {
            var products = await _client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt is null &&
                    product.ArchivedAt is null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product.ToPlan());
            }
            if (products.Length < pageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer is null ? Array.Empty<Subscription>() : await ListForCustomerAsync(customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = _limits.EnrollmentFor(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(plan => plan.Handle == productHandle)) return null;

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            async Task<Subscription?> FindExistingAsync() =>
                (await ListForCustomerAsync(customer, cancellationToken)).FirstOrDefault(s => s.Plan.Handle == productHandle);

            // A fresh read also covers other instances and replays outside Maxio's 60-minute token window.
            var existing = await FindExistingAsync();
            if (existing is not null) return new Enrollment(existing, false);

            var token = Token($"subscription:{customer.Reference}:{_family}:{productHandle}");
            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    reference = token,
                    payment_collection_method = "remittance"
                },
                uniqueness_token = token
            };
            try
            {
                var result = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var created = ToSubscription(result, customer);
                if (created?.Plan.Handle != productHandle) throw InvalidResponse();
                return new Enrollment(created, true);
            }
            catch (BillingException)
            {
                // A timeout or conflict does not tell us if the write committed. Never replay a blind POST.
                existing = await FindExistingAsync();
                if (existing is null) throw;
                return new Enrollment(existing, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing is not null) return existing;

        // Identity stores email but no given/family names. Both are required for signup.
        var body = new
        {
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var response = await _client.PostAsync<CustomerResponse>("customers.json", body, ct);
            return ValidateCustomer(response, reference);
        }
        catch (BillingException)
        {
            existing = await FindCustomerAsync(reference, ct);
            if (existing is null) throw;
            return existing;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await _client.LookupAsync<CustomerResponse>(path, ct);
        return response is null ? null : ValidateCustomer(response, reference);
    }

    private static Customer ValidateCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == reference ? customer : throw InvalidResponse();

    private async Task<IReadOnlyList<Subscription>> ListForCustomerAsync(Customer customer, CancellationToken ct)
    {
        var items = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        return items.Select(item => ToSubscription(item, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ToSubscription(SubscriptionResponse response, Customer customer)
    {
        var item = response?.Subscription ?? throw InvalidResponse();
        if (item.Customer != customer) throw InvalidResponse();
        // A customer can also own component-only subscriptions and plans in other families.
        if (item.Product is null || item.Product.ProductFamily?.Handle != _family) return null;
        if (item.Id <= 0 || string.IsNullOrWhiteSpace(item.State)) throw InvalidResponse();
        return new Subscription(item.Id, item.Product.ToPlan(item.ProductPriceInCents), item.Currency,
            item.State, item.NextAssessmentAt);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";
    private static string Token(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private record CustomerResponse(Customer Customer);
    private record Customer(long Id, string Reference);
    private record ProductResponse(Product Product);
    private record Family(string Handle, DateTimeOffset? ArchivedAt);
    private record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        Family ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
    {
        public SubscriptionPlan ToPlan(long? subscribedPrice = null)
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || Interval <= 0 ||
                string.IsNullOrWhiteSpace(IntervalUnit)) throw InvalidResponse();
            return new SubscriptionPlan(Handle, Name, subscribedPrice ?? PriceInCents ?? throw InvalidResponse(), Interval, IntervalUnit);
        }
    }
    private record SubscriptionResponse(SubscriptionData Subscription);
    private record SubscriptionData(long Id, Customer Customer, Product? Product, long? ProductPriceInCents,
        string? Currency, string State, DateTimeOffset? NextAssessmentAt);
}
