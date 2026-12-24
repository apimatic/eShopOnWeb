using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private const int PageSize = 200;
    // Bound lock memory independently of account count. Maxio's unique references, not
    // these local gates, enforce identity across processes and after ambiguous writes.
    private static readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _client;

    public MaxioBilling(MaxioClient client) => _client = client;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(_client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await _client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}&include_archived=false", cancellationToken);
            foreach (var row in products)
            {
                var product = row?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ProductFamily?.Handle == _client.FamilyHandle && product.ArchivedAt == null &&
                    product.RequireCreditCard == false && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(ToPlan(product));
            }
            if (products.Length < PageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ListForCustomerAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(p => p.ProductHandle == productHandle)) throw new BillingException(BillingError.UnknownPlan);

        var gate = _gates[(uint)userId.GetHashCode() % _gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
            if (existing != null) return new Enrollment(existing, false);

            var body = new
            {
                subscription = new
                {
                    customerId = customer.Id,
                    productHandle,
                    // Bill by invoice; automatic collection attempts an immediate charge even for card-optional products.
                    paymentCollectionMethod = "remittance",
                    reference = $"eshop-{customer.Id}-{productHandle}"
                }
            };
            try
            {
                var result = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var subscription = ToSubscription(result.Subscription, customer);
                if (subscription.Plan.ProductHandle != productHandle) throw new BillingException(BillingError.InvalidResponse);
                return new Enrollment(subscription, true);
            }
            catch (BillingException ex) when (ex.Error == BillingError.Rejected)
            {
                // A concurrent writer can have claimed the reference. Re-read, never blindly retry a POST.
                existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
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

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var response = await _client.LookupAsync(reference, token);
        return response == null ? null : VerifyCustomer(response.Customer, reference);
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken token)
    {
        var existing = await FindCustomerAsync(reference, token);
        if (existing != null) return existing;

        // Identity stores email but not personal names. Maxio requires both name fields.
        var body = new { customer = new { firstName = "eShop", lastName = "Shopper", email, reference } };
        try
        {
            var response = await _client.PostAsync<CustomerResponse>("customers.json", body, token);
            return VerifyCustomer(response.Customer, reference);
        }
        catch (BillingException ex) when (ex.Error == BillingError.Rejected)
        {
            existing = await FindCustomerAsync(reference, token);
            if (existing == null) throw;
            return existing;
        }
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingError.InvalidResponse);

    private async Task<Subscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken token) =>
        (await ListForCustomerAsync(customer, token)).FirstOrDefault(s => s.Plan.ProductHandle == handle);

    private async Task<IReadOnlyList<Subscription>> ListForCustomerAsync(Customer customer, CancellationToken token)
    {
        var rows = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", token);
        var results = new List<Subscription>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw new BillingException(BillingError.InvalidResponse);
            // Component-only subscriptions have no product. Preserve archived plans in account history.
            if (subscription.Product?.ProductFamily?.Handle == _client.FamilyHandle)
                results.Add(ToSubscription(subscription, customer));
        }
        return results;
    }

    private Subscription ToSubscription(MaxioSubscription? subscription, Customer customer)
    {
        if (subscription is not { Id: > 0, Product: not null } || subscription.Customer?.Id != customer.Id ||
            subscription.Product.ProductFamily?.Handle != _client.FamilyHandle ||
            string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency))
            throw new BillingException(BillingError.InvalidResponse);

        return new Subscription(subscription.Id, ToPlan(subscription.Product), subscription.Currency,
            subscription.State, subscription.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is not >= 0 || product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingError.InvalidResponse);

        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
            product.Interval.Value, product.IntervalUnit);
    }
}
