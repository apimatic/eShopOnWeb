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

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    // Bound local contention without keeping a lock per account forever. Maxio references
    // enforce uniqueness across processes and after a lost response.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _client;

    public MaxioSubscriptionService(MaxioClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(_client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await _client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", cancellationToken);
            foreach (var entry in products)
            {
                var product = entry?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle != _client.FamilyHandle || product.ArchivedAt != null ||
                    product.RequireCreditCard || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(product.Name) || product.PriceInCents is not >= 0 ||
                    product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
                {
                    throw InvalidResponse();
                }

                plans.Add(new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
                    product.Interval.Value, product.IntervalUnit));
            }

            if (products.Length < pageSize)
            {
                return plans;
            }
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ListForCustomerAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string planHandle, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(plan => plan.Handle == planHandle))
        {
            throw new BillingException(BillingFailure.UnknownPlan);
        }

        var reference = CustomerReference(userId);
        var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await FindCustomerAsync(reference, cancellationToken);
            if (customer == null)
            {
                customer = await CreateCustomerAsync(reference, email, cancellationToken);
            }

            var existing = await FindPlanAsync(customer, planHandle, cancellationToken);
            if (existing != null)
            {
                return new Enrollment(existing, false);
            }

            var request = new
            {
                subscription = new
                {
                    customerId = customer.Id,
                    productHandle = planHandle,
                    // Issue recurring invoices for cardless signup.
                    paymentCollectionMethod = "remittance",
                    reference = SubscriptionReference(userId, planHandle)
                }
            };

            try
            {
                var result = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", request, cancellationToken);
                var created = ToSubscription(result.Subscription, customer);
                if (created?.PlanHandle != planHandle)
                {
                    throw InvalidResponse();
                }

                return new Enrollment(created, true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // A different host may have won the race. Only accept the same customer's plan.
                existing = await FindPlanAsync(customer, planHandle, cancellationToken);
                if (existing == null) throw;
                return new Enrollment(existing, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string SubscriptionReference(string userId, string handle)
    {
        var bytes = Encoding.UTF8.GetBytes($"{userId.Length}:{userId}{handle}");
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var result = await _client.FindCustomerAsync(reference, token);
        return result == null ? null : ValidateCustomer(result.Customer, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // Identity stores no personal names. Maxio requires both fields.
        var body = new { customer = new { firstName = "eShop", lastName = "Shopper", email, reference } };
        try
        {
            var result = await _client.PostAsync<CustomerResponse>("customers.json", body, token);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            var customer = await FindCustomerAsync(reference, token);
            if (customer == null) throw;
            return customer;
        }
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private async Task<Subscription?> FindPlanAsync(Customer customer, string handle, CancellationToken token) =>
        (await ListForCustomerAsync(customer, token)).FirstOrDefault(s => s.PlanHandle == handle);

    private async Task<IReadOnlyList<Subscription>> ListForCustomerAsync(Customer customer, CancellationToken token)
    {
        var items = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", token);
        return items.Select(item => ToSubscription(item?.Subscription, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ToSubscription(MaxioSubscription? item, Customer customer)
    {
        if (item == null || item.Customer?.Id != customer.Id || item.Customer.Reference != customer.Reference)
        {
            throw InvalidResponse();
        }

        var product = item.Product;
        if (product?.ProductFamily?.Handle != _client.FamilyHandle)
        {
            return null;
        }

        if (item.Id <= 0 || string.IsNullOrWhiteSpace(item.State) || string.IsNullOrWhiteSpace(item.Currency) ||
            string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            item.ProductPriceInCents is not >= 0)
        {
            throw InvalidResponse();
        }

        return new Subscription(item.Id, product.Handle, product.Name, item.ProductPriceInCents.Value,
            item.Currency, item.State, item.NextAssessmentAt);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
