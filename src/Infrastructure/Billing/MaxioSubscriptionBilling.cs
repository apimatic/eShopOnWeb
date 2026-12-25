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

public class MaxioSubscriptionBilling : ISubscriptionBilling
{
    // Bound the lock count independently of user count. Maxio references and uniqueness tokens
    // cover retries across processes; these gates keep local double-clicks from racing the read.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _client;

    public MaxioSubscriptionBilling(MaxioClient client)
    {
        _client = client;
    }

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = await AvailablePlansAsync(cancellationToken);
        var site = await _client.GetAsync<SiteResponse>("site.json", cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Site?.Currency)) throw new BillingException(BillingError.InvalidResponse);
        return new PlanCatalog(site.Site.Currency, plans);
    }

    private async Task<List<SubscriptionPlan>> AvailablePlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(_client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await _client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ProductFamily?.Handle == _client.FamilyHandle && product.ArchivedAt == null &&
                    product.RequireCreditCard != true && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(ToPlan(product));
            }
            if (products.Length < pageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null) return Array.Empty<SubscriptionDetails>();
        return await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await AvailablePlansAsync(cancellationToken);
            if (!plans.Any(plan => plan.Handle == productHandle)) throw new BillingException(BillingError.UnknownPlan);

            var reference = CustomerReference(userId);
            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);
            var existing = await FindPlanSubscriptionAsync(customer, productHandle, cancellationToken);
            if (existing != null) return new Enrollment(existing, false);

            // Same logical signup, same UUID even after a timeout or process restart.
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}\n{_client.FamilyHandle}\n{productHandle}"));
            var token = new Guid(bytes.AsSpan(0, 16));
            var body = new
            {
                uniqueness_token = token,
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    reference = token.ToString(),
                    payment_collection_method = "remittance"
                }
            };
            try
            {
                var result = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var details = ToDetails(result.Subscription, customer);
                if (details.Plan.Handle != productHandle) throw new BillingException(BillingError.InvalidResponse);
                return new Enrollment(details, true);
            }
            catch (BillingException ex) when (ex.Error is BillingError.Pending or BillingError.Rejected)
            {
                // A consumed token only proves delivery, not that the first request succeeded.
                existing = await FindPlanSubscriptionAsync(customer, productHandle, cancellationToken);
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

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await _client.LookupCustomerAsync(reference, ct);
        return result == null ? null : ValidateCustomer(result.Customer, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no first/last name fields. Maxio requires both even without a card.
        var body = new { customer = new { reference, email, first_name = "eShop", last_name = "Shopper" } };
        try
        {
            var result = await _client.PostAsync<CustomerResponse>("customers.json", body, ct);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (BillingException ex) when (ex.Error is BillingError.Pending or BillingError.Rejected)
        {
            var existing = await FindCustomerAsync(reference, ct);
            if (existing == null) throw;
            return existing;
        }
    }

    private static Customer ValidateCustomer(Customer? customer, string reference)
    {
        if (customer == null || customer.Id <= 0 || customer.Reference != reference)
            throw new BillingException(BillingError.InvalidResponse);
        return customer;
    }

    private async Task<SubscriptionDetails?> FindPlanSubscriptionAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ReadSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<List<SubscriptionDetails>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var results = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var details = new List<SubscriptionDetails>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingError.InvalidResponse);
            // Maxio also permits subscriptions without a product in its new catalog.
            if (subscription.Product?.ProductFamily?.Handle == _client.FamilyHandle)
                details.Add(ToDetails(subscription, customer));
        }
        return details;
    }

    private SubscriptionDetails ToDetails(Subscription? subscription, Customer customer)
    {
        if (subscription == null || subscription.Id <= 0 || subscription.Customer?.Id != customer.Id ||
            subscription.Customer.Reference != customer.Reference ||
            subscription.Product?.ProductFamily?.Handle != _client.FamilyHandle ||
            string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency))
            throw new BillingException(BillingError.InvalidResponse);
        return new SubscriptionDetails(subscription.Id, ToPlan(subscription.Product), subscription.Currency,
            subscription.State, subscription.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is null or < 0 || product.Interval is null or <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingError.InvalidResponse);
        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value, product.Interval.Value, product.IntervalUnit);
    }
}
