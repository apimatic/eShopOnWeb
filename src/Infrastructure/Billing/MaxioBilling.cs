using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using static Microsoft.eShopWeb.Infrastructure.Billing.MaxioClient;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling : ISubscriptionBilling
{
    // Bound the number of locks. Maxio uniqueness tokens cover concurrent requests across hosts.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _client;

    public MaxioBilling(MaxioClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var items = await _client.ProductsAsync(page, pageSize, cancellationToken);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ArchivedAt != null || product.RequireCreditCard || string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                if (product.ProductFamily?.Handle is string family && family != _client.Family)
                    continue;

                plans.Add(ToPlan(product, product.PriceInCents));
            }

            if (items.Length < pageSize)
                return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await _client.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
            return Array.Empty<Subscription>();

        ValidateCustomer(customer, reference);
        return await ListForCustomerAsync(customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(p => p.Handle == productHandle))
            return null;

        var reference = CustomerReference(userId);
        var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(reference, email, cancellationToken);
            var subscriptions = await ListForCustomerAsync(customer, cancellationToken);
            var existing = Current(subscriptions, productHandle);
            if (existing != null)
                return new Enrollment(existing, Created: false);

            // A new enrollment after cancellation gets its own token. Retries share the original.
            var previousId = subscriptions.Where(s => s.Plan.Handle == productHandle)
                .Select(s => s.Id).DefaultIfEmpty().Max();
            var token = Token($"subscription:{customer.Id}:{previousId}:{productHandle}");
            try
            {
                var created = await _client.CreateSubscriptionAsync(customer.Id, productHandle, token, cancellationToken);
                var subscription = ToSubscription(created, customer);
                if (subscription?.Plan.Handle != productHandle)
                    throw InvalidResponse();

                return new Enrollment(subscription, Created: true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Conflict)
            {
                // A duplicate token does not prove that the first request succeeded.
                var recovered = Current(await ListForCustomerAsync(customer, cancellationToken), productHandle);
                if (recovered is null)
                    throw;
                return new Enrollment(recovered, Created: false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await _client.FindCustomerAsync(reference, ct);
        if (customer is null)
        {
            try
            {
                customer = await _client.CreateCustomerAsync(reference, email, Token($"customer:{reference}"), ct);
            }
            catch (BillingException ex) when (ex.Failure is BillingFailure.Conflict or BillingFailure.Rejected)
            {
                // A competing request may have claimed this unique reference.
                customer = await _client.FindCustomerAsync(reference, ct);
                if (customer is null)
                    throw;
            }
        }

        ValidateCustomer(customer, reference);
        return customer;
    }

    private async Task<IReadOnlyList<Subscription>> ListForCustomerAsync(Customer customer, CancellationToken ct)
    {
        var items = await _client.SubscriptionsAsync(customer.Id, ct);
        return items.Select(item => ToSubscription(item?.Subscription ?? throw InvalidResponse(), customer))
            .OfType<Subscription>().ToList();
    }

    private Subscription? ToSubscription(MaxioSubscription value, Customer customer)
    {
        if (value.Customer?.Id != customer.Id || value.Customer.Reference != customer.Reference)
            throw InvalidResponse();

        // Customer subscriptions can include productless entries and unrelated families.
        if (value.Product is null)
            return null;

        // Don't mistake incomplete billing data for proof that this user can enroll again.
        if (string.IsNullOrWhiteSpace(value.Product.ProductFamily?.Handle))
            throw InvalidResponse();
        if (value.Product.ProductFamily.Handle != _client.Family)
            return null;

        if (value.Id <= 0 || string.IsNullOrWhiteSpace(value.State))
            throw InvalidResponse();

        var plan = ToPlan(value.Product, value.ProductPriceInCents ?? value.Product.PriceInCents);
        return new Subscription(value.Id, plan, value.State, value.NextAssessmentAt, value.Currency);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price is null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, product.Interval, product.IntervalUnit);
    }

    private static void ValidateCustomer(Customer customer, string reference)
    {
        if (customer.Id <= 0 || customer.Reference != reference)
            throw InvalidResponse();
    }

    private static Subscription? Current(IEnumerable<Subscription> subscriptions, string handle) =>
        subscriptions.FirstOrDefault(s => s.Plan.Handle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string key) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)).ToString();
}
