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
    // Bound local contention without retaining a lock per shopper. Across hosts Maxio enforces
    // unique customer references and the same uniqueness_token for the same logical write.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var family = Uri.EscapeDataString(client.Family);
        for (int page = 1; ; page++)
        {
            var products = await client.SendAsync<ProductEnvelope[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false",
                cancellationToken) ?? throw InvalidResponse();
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ArchivedAt == null && product.ProductFamily?.ArchivedAt == null &&
                    InFamily(product) && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product.ToPlan());
            }
            if (products.Length < pageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(Reference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var reference = Reference(userId);
        var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle))
                throw new MaxioException(MaxioFailure.UnknownPlan);

            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);

            Subscription? Existing(IEnumerable<Subscription> subscriptions) => subscriptions.FirstOrDefault(s =>
                s.Plan.Handle == productHandle && s.State is not ("canceled" or "expired" or "failed_to_create"));

            var history = await ReadSubscriptionsAsync(customer, cancellationToken);
            var existing = Existing(history);
            if (existing != null) return new Enrollment(existing, false);

            // A deliberate re-enrollment after cancellation is a different logical write.
            var previousId = history.Where(s => s.Plan.Handle == productHandle).Max(s => (long?)s.Id);
            var token = Token($"subscription:{reference}:{productHandle}:{previousId}");
            var payload = new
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
                var result = await client.SendAsync<SubscriptionEnvelope>("subscriptions.json", cancellationToken, payload);
                var subscription = result?.Subscription ?? throw InvalidResponse();
                if (subscription.Product?.Handle != productHandle || !InFamily(subscription.Product)) throw InvalidResponse();
                if (subscription.State == "failed_to_create") throw new MaxioException(MaxioFailure.Rejected);
                return new Enrollment(subscription.ToSubscription(customer), true);
            }
            catch (MaxioException ex) when (NeedsReconciliation(ex))
            {
                // A lost response or concurrent writer is not evidence that a second POST is safe.
                var recovered = Existing(await ReadSubscriptionsAsync(customer, cancellationToken));
                if (recovered == null) throw;
                return new Enrollment(recovered, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await client.SendAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowMissing: true);
        return result?.VerifiedCustomer(reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no first/last name fields. Use a generic salutation instead of inferring a person's name.
        var payload = new
        {
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var result = await client.SendAsync<CustomerEnvelope>("customers.json", ct, payload);
            return result?.VerifiedCustomer(reference) ?? throw InvalidResponse();
        }
        catch (MaxioException ex) when (NeedsReconciliation(ex))
        {
            var recovered = await FindCustomerAsync(reference, ct);
            if (recovered == null) throw;
            return recovered;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var results = await client.SendAsync<SubscriptionEnvelope[]>($"customers/{customer.Id}/subscriptions.json", ct)
            ?? throw InvalidResponse();
        var subscriptions = new List<Subscription>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw InvalidResponse();
            // Component-only subscriptions have no associated plan.
            if (subscription.Product is { } product && InFamily(product))
                subscriptions.Add(subscription.ToSubscription(customer));
        }
        return subscriptions;
    }

    private bool InFamily(Product product) => product.ProductFamily?.Handle is not string handle || handle == client.Family;
    private static bool NeedsReconciliation(MaxioException ex) => ex.Failure is
        MaxioFailure.Conflict or MaxioFailure.Rejected or MaxioFailure.Timeout or MaxioFailure.Upstream;
    private static string Reference(string userId) => $"eshop-{userId}";
    private static string Token(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static MaxioException InvalidResponse() => new(MaxioFailure.Upstream);

    private record Customer(long Id, string? Reference);
    private record CustomerEnvelope(Customer? Customer)
    {
        public Customer VerifiedCustomer(string reference) => Customer is { Id: > 0 } && Customer.Reference == reference
            ? Customer : throw InvalidResponse();
    }

    private record Family(string? Handle, DateTimeOffset? ArchivedAt);
    private record ProductEnvelope(Product? Product);
    private record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        Family? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
    {
        public SubscriptionPlan ToPlan(long? subscribedPrice = null)
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) ||
                Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit)) throw InvalidResponse();
            return new SubscriptionPlan(Handle, Name, subscribedPrice ?? PriceInCents ?? throw InvalidResponse(), Interval, IntervalUnit);
        }
    }

    private record SubscriptionEnvelope(BillingSubscription? Subscription);
    private record BillingSubscription(long Id, Customer? Customer, Product? Product, long? ProductPriceInCents,
        string? Currency, string? State, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt)
    {
        public Subscription ToSubscription(Customer owner)
        {
            if (Id <= 0 || Product == null || string.IsNullOrWhiteSpace(State) ||
                (Customer != null && (Customer.Id != owner.Id || (Customer.Reference != null && Customer.Reference != owner.Reference))))
                throw InvalidResponse();
            return new Subscription(Id, Product.ToPlan(ProductPriceInCents), Currency, State, NextAssessmentAt ?? CurrentPeriodEndsAt);
        }
    }
}
