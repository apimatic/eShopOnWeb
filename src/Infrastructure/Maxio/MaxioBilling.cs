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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;
    private readonly string _family;
    private readonly bool _sandboxOnly;
    // Bounded lock stripes avoid retaining a lock for every customer. Maxio tokens protect across hosts.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioBilling(MaxioClient client, IOptions<MaxioOptions> options, bool sandboxOnly)
    {
        _client = client;
        _family = options.Value.ProductFamilyHandle!;
        _sandboxOnly = sandboxOnly;
    }

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var site = (await _client.GetAsync<SiteResponse>("site.json", ct)).Site;
        if (string.IsNullOrWhiteSpace(site?.Currency)) throw new BillingException(BillingFailure.InvalidResponse);
        if (_sandboxOnly && !site.Test) throw new BillingException(BillingFailure.Unavailable);
        return site;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct) =>
        await ListPlansAsync(await ReadSiteAsync(ct), ct);

    private async Task<List<SubscriptionPlan>> ListPlansAsync(Site site, CancellationToken ct)
    {
        const int pageSize = 200;
        var result = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await _client.GetAsync<ProductResponse[]>(
                $"products.json?page={page}&per_page={pageSize}&include_archived=false", ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    result.Add(ToPlan(product, site.Currency!, product.PriceInCents));
            }
            if (products.Length < pageSize) return result;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var site = await ReadSiteAsync(ct);
        var customer = await LookupAsync(Reference(userId), ct);
        return customer == null ? Array.Empty<SubscriptionDetails>() : await ListAsync(customer, site, ct);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var reference = Reference(userId);
        var gate = _locks[(uint)reference.GetHashCode() % _locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            var site = await ReadSiteAsync(ct);
            if (!(await ListPlansAsync(site, ct)).Any(p => p.ProductHandle == productHandle))
                throw new BillingException(BillingFailure.InvalidPlan);

            var customer = await GetOrCreateAsync(reference, email, ct);
            var existing = await FindAsync(customer, site, productHandle, ct);
            if (existing != null) return new Enrollment(existing, false);

            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
                },
                uniqueness_token = Token($"enroll:{customer.Id}:{productHandle}")
            };
            SubscriptionResponse result;
            try
            {
                result = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, ct);
            }
            catch (BillingException ex) when (ex.Failure != BillingFailure.Rejected)
            {
                // A lost response or a duplicate token is not proof of success. Never replay the POST here.
                var recovered = await FindAsync(customer, site, productHandle, ct);
                if (recovered == null) throw;
                return new Enrollment(recovered, false);
            }
            var subscription = ToDetails(result, customer, site);
            if (subscription.Plan.ProductHandle != productHandle) throw new BillingException(BillingFailure.InvalidResponse);
            if (subscription.State == "failed_to_create") throw new BillingException(BillingFailure.Rejected);
            return new Enrollment(subscription, true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer?> LookupAsync(string reference, CancellationToken ct)
    {
        var result = await _client.LookupAsync(reference, ct);
        return result == null ? null : ValidateCustomer(result, reference);
    }

    private async Task<Customer> GetOrCreateAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await LookupAsync(reference, ct);
        if (customer != null) return customer;

        var body = new
        {
            // Identity has no personal name fields. Do not infer a legal name from an email address.
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            return ValidateCustomer(await _client.PostAsync<CustomerResponse>("customers.json", body, ct), reference);
        }
        catch (BillingException)
        {
            // Also handles a concurrent creator winning the unique customer reference race (422).
            var recovered = await LookupAsync(reference, ct);
            if (recovered == null) throw;
            return recovered;
        }
    }

    private static Customer ValidateCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<SubscriptionDetails?> FindAsync(Customer customer, Site site, string handle, CancellationToken ct) =>
        (await ListAsync(customer, site, ct)).FirstOrDefault(s => s.Plan.ProductHandle == handle &&
            s.State is not ("expired" or "canceled" or "failed_to_create"));

    private async Task<List<SubscriptionDetails>> ListAsync(Customer customer, Site site, CancellationToken ct)
    {
        var rows = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var result = new List<SubscriptionDetails>();
        foreach (var row in rows)
        {
            if (row?.Subscription == null) throw new BillingException(BillingFailure.InvalidResponse);
            if (row.Subscription.Product?.ProductFamily?.Handle == _family)
                result.Add(ToDetails(row, customer, site));
        }
        return result;
    }

    private SubscriptionDetails ToDetails(SubscriptionResponse row, Customer customer, Site site)
    {
        var sub = row.Subscription;
        if (sub == null || sub.Id <= 0 || string.IsNullOrWhiteSpace(sub.State) ||
            sub.Customer?.Id != customer.Id || (sub.Customer.Reference != null && sub.Customer.Reference != customer.Reference) ||
            sub.Product?.ProductFamily?.Handle != _family)
            throw new BillingException(BillingFailure.InvalidResponse);

        var plan = ToPlan(sub.Product, sub.Currency ?? site.Currency!, sub.ProductPriceInCents ?? sub.Product.PriceInCents);
        return new SubscriptionDetails(sub.Id, plan, sub.State, sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, string currency, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) || price == null ||
            product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);
        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }

    private static string Reference(string userId) => $"eshop-{userId}";
    private static string Token(string operation) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operation)));
}
