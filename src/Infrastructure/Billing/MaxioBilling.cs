using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling(MaxioClient client) : ISubscriptionBilling
{
    // A bounded set of locks serializes customer creation even for two different plans.
    // Maxio references and uniqueness tokens also protect writes across app instances.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (int page = 1; ; page++)
        {
            var products = await client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle == client.FamilyHandle && product.ProductFamily.ArchivedAt == null
                    && product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans.Add(product.ToPlan());
                }
            }

            if (products.Length < pageSize)
                return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = _locks[(uint)userId.GetHashCode() % _locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle))
                return null;

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var subscriptions = await ReadSubscriptionsAsync(customer, cancellationToken);
            var existing = CurrentSubscription(subscriptions, productHandle);
            if (existing != null)
                return new Enrollment(existing, false);

            // A new enrollment after cancellation must not reuse the previous write's token.
            var previous = subscriptions.Where(s => s.Plan.Handle == productHandle).Max(s => (long?)s.Id);
            var token = Token($"subscription:{customer.Id}:{productHandle}:{previous}");
            var request = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = "remittance",
                    reference = token
                },
                uniqueness_token = token
            };

            try
            {
                var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", request, cancellationToken);
                var created = MapSubscription(result.Subscription, customer);
                if (created?.Plan.Handle != productHandle)
                    throw InvalidResponse();

                return new Enrollment(created, true);
            }
            catch (BillingException ex) when (CanReconcile(ex))
            {
                var current = CurrentSubscription(await ReadSubscriptionsAsync(customer, cancellationToken), productHandle);
                if (current == null)
                    throw;

                return new Enrollment(current, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static Subscription? CurrentSubscription(IEnumerable<Subscription> subscriptions, string handle) =>
        subscriptions.FirstOrDefault(s => s.Plan.Handle == handle
            && s.State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended"));

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await client.FindAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
        return result == null ? null : ValidateCustomer(result.Customer, reference);
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(reference, ct);
        if (customer != null)
            return customer;

        var request = new
        {
            // Identity has no first/last names. Keep the email in the email field only.
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var result = await client.PostAsync<CustomerResponse>("customers.json", request, ct);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (BillingException ex) when (CanReconcile(ex))
        {
            customer = await FindCustomerAsync(reference, ct);
            if (customer == null)
                throw;

            return customer;
        }
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var results = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<Subscription>();
        foreach (var result in results)
        {
            var subscription = MapSubscription(result?.Subscription, customer);
            if (subscription != null)
                subscriptions.Add(subscription);
        }

        return subscriptions;
    }

    private Subscription? MapSubscription(MaxioSubscription? source, Customer customer)
    {
        if (source == null || source.Id <= 0 || string.IsNullOrWhiteSpace(source.State) || source.Customer != customer)
            throw InvalidResponse();

        var product = source.Product;
        if (product?.ProductFamily?.Handle != client.FamilyHandle || string.IsNullOrWhiteSpace(product.Handle))
            return null;

        return new Subscription(source.Id, product.ToPlan(source.ProductPriceInCents), source.Currency, source.State,
            source.NextAssessmentAt ?? source.CurrentPeriodEndsAt);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";
    private static string Token(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static bool CanReconcile(BillingException ex) => ex.Failure is BillingFailure.Conflict
        or BillingFailure.Rejected or BillingFailure.Timeout or BillingFailure.InvalidResponse;

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private record ProductResponse(Product? Product);
    private record Family(string? Handle, DateTimeOffset? ArchivedAt);
    private record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        Family? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
    {
        public SubscriptionPlan ToPlan(long? subscribedPrice = null)
        {
            var price = subscribedPrice ?? PriceInCents;
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price == null
                || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
                throw InvalidResponse();

            return new SubscriptionPlan(Handle, Name, price.Value, Interval, IntervalUnit);
        }
    }

    private record CustomerResponse(Customer? Customer);
    private record Customer(long Id, string? Reference);
    private record SubscriptionResponse(MaxioSubscription? Subscription);
    private record MaxioSubscription(long Id, string? State, string? Currency, Customer? Customer, Product? Product,
        long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
}
