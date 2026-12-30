using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionBilling(MaxioClient client, AppIdentityDbContext identity) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var (_, plans) = await ReadCatalogAsync(cancellationToken);
        return plans;
    }

    private async Task<(Site, List<SubscriptionPlan>)> ReadCatalogAsync(CancellationToken ct)
    {
        var site = (await client.GetSiteAsync(ct)).Site;
        if (site?.RelationshipInvoicingEnabled == null || string.IsNullOrWhiteSpace(site.Currency))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.GetProductsAsync(page, pageSize, ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == client.FamilyHandle && product.ProductFamily.ArchivedAt == null
                    && product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans.Add(ToPlan(product, product.PriceInCents, site.Currency));
                }
            }

            if (products.Length < pageSize)
            {
                return (site, plans);
            }
        }
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var (site, plans) = await ReadCatalogAsync(cancellationToken);
        if (!plans.Any(p => p.ProductHandle == productHandle))
        {
            throw new BillingException(BillingFailure.UnknownPlan);
        }

        await using var lease = await EnrollmentLock.AcquireAsync(identity, userId, cancellationToken);
        var customer = await EnsureCustomerAsync(userId, email, cancellationToken);
        var existing = await FindPlanAsync(customer, productHandle, cancellationToken);
        if (existing != null)
        {
            return new Enrollment(existing, false);
        }

        var reference = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}:{productHandle}")));
        var method = site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
        // Once submitted, finish the write under the lock even if the shopper disconnects.
        // The HTTP client still enforces its timeout.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var response = await client.CreateSubscriptionAsync(customer.Id, productHandle, reference, method, CancellationToken.None);
            var subscription = ToSubscription(response.Subscription, customer);
            if (subscription.Plan.ProductHandle != productHandle)
            {
                throw new BillingException(BillingFailure.InvalidResponse);
            }

            return new Enrollment(subscription, true);
        }
        catch (BillingException)
        {
            var recovered = await FindPlanAsync(customer, productHandle, cancellationToken);
            if (recovered == null) throw;
            return new Enrollment(recovered, false);
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string userId, string email, CancellationToken ct)
    {
        var reference = CustomerReference(userId);
        var customer = await client.FindCustomerAsync(reference, ct);
        if (customer != null) return customer;

        try
        {
            return await client.CreateCustomerAsync(reference, email, ct);
        }
        catch (BillingException)
        {
            // Another caller may have won Maxio's unique customer reference, or the response was lost.
            customer = await client.FindCustomerAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    private async Task<Subscription?> FindPlanAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ReadSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.ProductHandle == handle);

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var responses = await client.ListSubscriptionsAsync(customer.Id, ct);
        var subscriptions = new List<Subscription>();
        foreach (var item in responses)
        {
            var sub = item?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            // Component-only subscriptions have no product. Never mistake a malformed
            // listing for an empty account and proceed to bill a second time.
            if (sub.Product == null) continue;
            if (string.IsNullOrWhiteSpace(sub.Product.ProductFamily?.Handle))
            {
                throw new BillingException(BillingFailure.InvalidResponse);
            }

            if (sub.Product.ProductFamily.Handle == client.FamilyHandle)
            {
                subscriptions.Add(ToSubscription(sub, customer));
            }
        }
        return subscriptions;
    }

    private Subscription ToSubscription(MaxioSubscription sub, Customer customer)
    {
        if (sub == null || sub.Id <= 0 || sub.Customer != customer || string.IsNullOrWhiteSpace(sub.State)
            || sub.Product?.ProductFamily?.Handle != client.FamilyHandle)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        var plan = ToPlan(sub.Product, sub.ProductPriceInCents ?? sub.Product.PriceInCents, sub.Currency);
        return new Subscription(sub.Id, plan, sub.State, sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, long? cents, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
            || cents == null || string.IsNullOrWhiteSpace(currency) || product.Interval is not > 0
            || string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        return new SubscriptionPlan(product.Handle, product.Name, cents.Value,
            currency, product.Interval.Value, product.IntervalUnit);
    }
}
