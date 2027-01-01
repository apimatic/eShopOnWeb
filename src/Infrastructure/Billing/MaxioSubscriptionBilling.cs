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

public sealed class MaxioSubscriptionBilling : ISubscriptionBilling
{
    private const int PageSize = 200;
    private readonly MaxioClient _client;

    // Bounded locks serialize double-clicks locally. Maxio's unique references and
    // uniqueness_token protect the same operations across processes and lost replies.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioSubscriptionBilling(MaxioClient client) => _client = client;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct) =>
        await GetPlansAsync(await GetSiteAsync(ct), ct);

    private async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var response = await _client.SendAsync<SiteResponse>("site.json", ct);
        if (string.IsNullOrWhiteSpace(response.Site?.Currency) || response.Site.RelationshipInvoicingEnabled is null)
            throw new BillingException();
        return response.Site;
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(Site site, CancellationToken ct)
    {
        var family = Uri.EscapeDataString(_client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}";
            var products = await _client.SendAsync<ProductResponse[]>(path, ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException();
                if (product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle) &&
                    (product.ProductFamily is null || product.ProductFamily.Handle == _client.FamilyHandle))
                {
                    plans.Add(product.ToPlan(site.Currency));
                }
            }

            if (products.Length < PageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(Reference(userId), ct);
        return customer is null ? Array.Empty<Subscription>() : await GetSubscriptionsAsync(customer, ct);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var reference = Reference(userId);
        var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            var site = await GetSiteAsync(ct);
            var plans = await GetPlansAsync(site, ct);
            if (!plans.Any(plan => plan.Handle == productHandle)) return null;

            var customer = await FindCustomerAsync(reference, ct) ?? await CreateCustomerAsync(reference, email, ct);
            var subscriptions = await GetSubscriptionsAsync(customer, ct);
            var existing = Current(subscriptions, productHandle);
            if (existing is not null) return new Enrollment(existing, false);

            // A subsequent enrollment after cancellation is a different operation.
            var previousId = subscriptions.Where(s => s.Plan.Handle == productHandle)
                .Select(s => s.Id).DefaultIfEmpty().Max();
            return await EnrollAsync(customer, productHandle, site, previousId, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Enrollment> EnrollAsync(Customer customer, string handle, Site site, long previousId, CancellationToken ct)
    {
        // No payment profile is collected. Select invoicing for the site's billing architecture.
        var method = site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
        var body = new
        {
            subscription = new { customer_id = customer.Id, product_handle = handle, payment_collection_method = method },
            uniqueness_token = Token($"subscription:{customer.Id}:{handle}:{method}:{previousId}")
        };
        try
        {
            var result = await _client.SendAsync<SubscriptionResponse>("subscriptions.json", ct, body);
            var created = result.Subscription?.ToSubscription(customer);
            if (created?.Plan.Handle != handle || result.Subscription?.Product?.ProductFamily?.Handle != _client.FamilyHandle)
                throw new BillingException();
            return new Enrollment(created, true);
        }
        catch (BillingException ex) when (CanReconcile(ex))
        {
            var recovered = Current(await GetSubscriptionsAsync(customer, ct), handle);
            if (recovered is null) throw;
            return new Enrollment(recovered, false);
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await _client.LookupAsync(reference, ct);
        return result is null ? null : CheckCustomer(result, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var body = new
        {
            // Identity has an email address but no given or family name fields.
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var result = await _client.SendAsync<CustomerResponse>("customers.json", ct, body);
            return CheckCustomer(result, reference);
        }
        catch (BillingException ex) when (CanReconcile(ex))
        {
            var recovered = await FindCustomerAsync(reference, ct);
            if (recovered is null) throw;
            return recovered;
        }
    }

    private async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var items = await _client.SendAsync<SubscriptionResponse[]>(
            $"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<Subscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw new BillingException();
            // Maxio also permits component-only subscriptions without an associated product.
            if (subscription.Product is null) continue;
            var family = subscription.Product.ProductFamily?.Handle ?? throw new BillingException();
            if (family == _client.FamilyHandle)
            {
                subscriptions.Add(subscription.ToSubscription(customer));
            }
        }

        return subscriptions;
    }

    private static Customer CheckCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new BillingException();

    private static Subscription? Current(IEnumerable<Subscription> subscriptions, string handle) =>
        subscriptions.FirstOrDefault(s => s.Plan.Handle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private static bool CanReconcile(BillingException ex) =>
        ex.Failure is BillingFailure.Conflict or BillingFailure.Rejected or BillingFailure.Timeout;

    private static string Reference(string userId) => $"eshop-{userId}";

    private static string Token(string operation) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operation)));
}
