using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling(MaxioClient client, EnrollmentLock enrollmentLock) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var products = await AvailableProductsAsync(ct);
        var site = await client.GetSiteAsync(ct);
        return products.Select(p => Plan(p, site.Currency, p.PriceInCents)).ToList();
    }

    private async Task<List<Product>> AvailableProductsAsync(CancellationToken ct) =>
        (await client.ListProductsAsync(ct)).Where(p =>
            p.ProductFamily?.Handle == client.FamilyHandle && p.ProductFamily.ArchivedAt == null
            && p.ArchivedAt == null && !p.RequireCreditCard && !string.IsNullOrWhiteSpace(p.Handle)).ToList();

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var customer = await GetCustomerAsync(userId, email: null, ct);
        return customer == null ? [] : await ReadSubscriptionsAsync(customer, ct);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var product = (await AvailableProductsAsync(ct)).FirstOrDefault(p => p.Handle == productHandle);
        if (product == null)
            throw new BillingException(BillingFailure.UnknownPlan);

        var site = await client.GetSiteAsync(ct);
        // Fail before writing any customer or invoice if the quoted plan is incomplete.
        _ = Plan(product, site.Currency, product.PriceInCents);

        return await enrollmentLock.RunAsync(userId, async () =>
        {
            var customer = await GetCustomerAsync(userId, email, ct) ?? throw MaxioClient.InvalidResponse();
            var subscriptions = await ReadSubscriptionsAsync(customer, ct);
            var matching = subscriptions.Where(s => s.Plan.Handle == productHandle).ToList();
            var existing = matching.FirstOrDefault(s => s.State is not ("canceled" or "expired" or "failed_to_create"));
            if (existing != null)
                return new Enrollment(existing, false);

            // Stable for retries, distinct for a new enrollment after cancellation/expiration.
            var previous = matching.Max(s => (long?)s.Id);
            var key = Encoding.UTF8.GetBytes($"{customer.Id}:{previous}:{productHandle}");
            var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(key));
            Subscription subscription;
            var created = true;
            ct.ThrowIfCancellationRequested();
            try
            {
                // Finish an in-flight write under the lock even if the browser disconnects.
                subscription = await client.CreateSubscriptionAsync(customer.Id, productHandle, reference, site, CancellationToken.None);
            }
            catch (BillingException)
            {
                // A timeout or duplicate reference can mean Maxio already committed.
                // Only reconcile by reading. Never retry a POST blindly.
                var recovered = await client.FindSubscriptionAsync(reference, ct);
                if (recovered == null)
                    throw;

                subscription = recovered;
                created = false;
            }

            if (subscription.Product?.Handle != productHandle || subscription.Product.ProductFamily?.Handle != client.FamilyHandle)
                throw MaxioClient.InvalidResponse();

            return new Enrollment(Details(subscription, customer), created);
        }, ct);
    }

    private async Task<Customer?> GetCustomerAsync(string userId, string? email, CancellationToken ct)
    {
        var reference = $"eshop-{userId}";
        var customer = await client.FindCustomerAsync(reference, ct);
        if (customer == null && email != null)
        {
            try
            {
                customer = await client.CreateCustomerAsync(reference, email, ct);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // Another writer may have won the unique customer reference.
                customer = await client.FindCustomerAsync(reference, ct);
                if (customer == null)
                    throw;
            }
        }

        if (customer != null && (customer.Id <= 0 || customer.Reference != reference))
            throw MaxioClient.InvalidResponse();

        return customer;
    }

    private async Task<List<SubscriptionDetails>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var rows = await client.ListSubscriptionsAsync(customer.Id, ct);
        var result = new List<SubscriptionDetails>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw MaxioClient.InvalidResponse();
            // Maxio also supports subscriptions composed entirely of components.
            if (subscription.Product == null)
                continue;
            if (string.IsNullOrWhiteSpace(subscription.Product.ProductFamily?.Handle))
                throw MaxioClient.InvalidResponse();
            if (subscription.Product.ProductFamily.Handle == client.FamilyHandle)
                result.Add(Details(subscription, customer));
        }
        return result;
    }

    private static SubscriptionDetails Details(Subscription subscription, Customer owner)
    {
        if (subscription.Customer?.Id != owner.Id || subscription.Customer.Reference != owner.Reference ||
            subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || subscription.Product == null)
            throw MaxioClient.InvalidResponse();

        // A grandfathered subscription can differ from today's catalog price.
        var plan = Plan(subscription.Product, subscription.Currency,
            subscription.ProductPriceInCents ?? subscription.Product.PriceInCents);
        return new SubscriptionDetails(subscription.Id, plan, subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan Plan(Product product, string currency, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Name) || string.IsNullOrWhiteSpace(product.Handle) ||
            string.IsNullOrWhiteSpace(currency) || price == null || product.Interval < 1 ||
            string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw MaxioClient.InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }
}
