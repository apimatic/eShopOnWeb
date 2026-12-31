using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBilling(MaxioClient client, AppIdentityDbContext identity) : ISubscriptionBilling
{
    // Bound lock storage independently of account count. Serialize even different
    // plan requests for one shopper because they share the same customer.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await ReadSiteAsync(cancellationToken);
        return await ReadPlansAsync(site.Currency, cancellationToken);
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await LookupAsync($"eshop-{userId}", cancellationToken);
        return customer == null ? [] : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var site = await ReadSiteAsync(cancellationToken);
        var plans = await ReadPlansAsync(site.Currency, cancellationToken);
        if (!plans.Any(plan => plan.Handle == productHandle))
        {
            throw new BillingException(BillingError.UnknownPlan);
        }

        var gate = Gates[(uint)userId.GetHashCode(StringComparison.Ordinal) % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var reference = $"eshop-{userId}";
            if (!identity.Database.IsSqlServer())
            {
                return await EnrollAsync(site, reference, email, productHandle, cancellationToken);
            }

            // Coordinate replicas sharing the Identity database. The transaction owns
            // only the application lock, with no local subscription data or row locks.
            await using var transaction = await identity.Database.BeginTransactionAsync(cancellationToken);
            var result = await identity.Database.SqlQuery<int>($"""
                DECLARE @status int;
                EXEC @status = sys.sp_getapplock @Resource={reference}, @LockMode='Exclusive',
                    @LockOwner='Transaction', @LockTimeout=15000;
                SELECT @status AS [Value];
                """).ToListAsync(cancellationToken);
            if (result.Single() < 0) throw new BillingException(BillingError.Unavailable);
            return await EnrollAsync(site, reference, email, productHandle, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Enrollment> EnrollAsync(Site site, string reference, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var customer = await LookupAsync(reference, cancellationToken)
            ?? await CreateCustomerAsync(reference, email, cancellationToken);
        var existing = await FindPlanAsync(customer, productHandle, cancellationToken);
        if (existing != null)
        {
            return new Enrollment(existing, false);
        }

        // A stable external reference also identifies a write whose response was lost.
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}:{productHandle}"));
        var body = new
        {
            subscription = new
            {
                customer_id = customer.Id,
                product_handle = productHandle,
                reference = $"eshop-{Convert.ToHexString(key)}",
                payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };

        try
        {
            var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
            var subscription = MapSubscription(result, customer);
            if (subscription.Plan.Handle != productHandle)
            {
                throw new BillingException(BillingError.InvalidResponse);
            }
            return new Enrollment(subscription, true);
        }
        catch (BillingException ex) when (ex.Error == BillingError.Rejected)
        {
            // A concurrent writer may have won. Reconcile with Maxio, never replay a POST.
            existing = await FindPlanAsync(customer, productHandle, cancellationToken);
            if (existing == null) throw;
            return new Enrollment(existing, false);
        }
    }

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var response = await client.GetAsync<SiteResponse>("site.json", ct);
        return !string.IsNullOrWhiteSpace(response.Site?.Currency)
            ? response.Site : throw new BillingException(BillingError.InvalidResponse);
    }

    private async Task<List<SubscriptionPlan>> ReadPlansAsync(string currency, CancellationToken ct)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false";
            var products = await client.GetAsync<ProductResponse[]>(path, ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ArchivedAt == null && !product.RequireCreditCard &&
                    !string.IsNullOrWhiteSpace(product.Handle) && product.ProductFamily?.Handle == client.FamilyHandle)
                {
                    plans.Add(MapPlan(product, product.PriceInCents, currency));
                }
            }

            if (products.Length < pageSize) return plans;
        }
    }

    private async Task<Customer?> LookupAsync(string reference, CancellationToken ct)
    {
        var response = await client.FindCustomerAsync(reference, ct);
        return response == null ? null : CheckCustomer(response, reference);
    }

    private static Customer CheckCustomer(CustomerResponse response, string reference)
    {
        if (response.Customer is not { Id: > 0 } || response.Customer.Reference != reference)
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
        return response.Customer;
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores no personal names. Maxio requires both fields.
        var body = new { customer = new { reference, email, first_name = "eShop", last_name = "Shopper" } };
        try
        {
            var response = await client.PostAsync<CustomerResponse>("customers.json", body, ct);
            return CheckCustomer(response, reference);
        }
        catch (BillingException ex) when (ex.Error == BillingError.Rejected)
        {
            // Maxio enforces unique customer references and returns 422 on a collision.
            var customer = await LookupAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private async Task<Subscription?> FindPlanAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ReadSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var items = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<Subscription>();
        foreach (var item in items)
        {
            if (item?.Subscription == null) throw new BillingException(BillingError.InvalidResponse);
            var sub = item.Subscription;
            // Maxio also supports productless (component-only) subscriptions.
            if (sub.Product == null || string.IsNullOrWhiteSpace(sub.Product.Handle)) continue;
            if (string.IsNullOrWhiteSpace(sub.Product.ProductFamily?.Handle))
            {
                throw new BillingException(BillingError.InvalidResponse);
            }
            if (sub.Product.ProductFamily.Handle == client.FamilyHandle)
            {
                subscriptions.Add(MapSubscription(item, customer));
            }
        }
        return subscriptions;
    }

    private Subscription MapSubscription(SubscriptionResponse response, Customer customer)
    {
        var sub = response.Subscription;
        if (sub is not { Id: > 0, Product: not null } || sub.Customer?.Id != customer.Id ||
            sub.Customer.Reference != customer.Reference || string.IsNullOrWhiteSpace(sub.State) ||
            sub.Product.ProductFamily?.Handle != client.FamilyHandle)
        {
            throw new BillingException(BillingError.InvalidResponse);
        }

        // The enrolled price can differ from today's catalog price.
        var plan = MapPlan(sub.Product, sub.ProductPriceInCents ?? sub.Product.PriceInCents, sub.Currency);
        return new Subscription(sub.Id, plan, sub.State, sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan MapPlan(Product product, long? price, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price == null || string.IsNullOrWhiteSpace(currency) || product.Interval < 1 ||
            string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }
}
