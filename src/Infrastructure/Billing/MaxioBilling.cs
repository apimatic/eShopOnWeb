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

public sealed class MaxioBilling(MaxioClient client, AppIdentityDbContext identity) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return await GetPlansAsync(site, cancellationToken);
    }

    private async Task<Site> GetSiteAsync(CancellationToken token)
    {
        var site = (await client.GetAsync<SiteResponse>("site.json", token)).Site;
        return !string.IsNullOrWhiteSpace(site?.Currency) ? site : throw InvalidResponse();
    }

    private async Task<List<SubscriptionPlan>> GetPlansAsync(Site site, CancellationToken token)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", token);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle)
                    && product.ProductFamily?.Handle == client.FamilyHandle)
                {
                    plans.Add(ToPlan(product, site.Currency));
                }
            }

            if (products.Length < pageSize)
            {
                return plans;
            }
        }
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string planHandle, CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var plans = await GetPlansAsync(site, cancellationToken);
        if (!plans.Any(p => p.Handle == planHandle))
        {
            throw new BillingException(BillingError.UnknownPlan);
        }

        await using var lease = await EnrollmentLock.AcquireAsync(identity, userId, cancellationToken);
        var customer = await GetOrCreateCustomerAsync(CustomerReference(userId), email, cancellationToken);
        var existing = await FindEnrollmentAsync(customer, planHandle, cancellationToken);
        if (existing != null)
        {
            return new Enrollment(existing, false);
        }

        var reference = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{customer.Reference}:{planHandle}")));
        var payload = new
        {
            subscription = new
            {
                customer_id = customer.Id,
                product_handle = planHandle,
                reference,
                payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };

        // Once a write starts, keep the lock until the bounded HTTP call finishes, even if
        // the shopper closes the page. A retry must see the result of the first request.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", payload, CancellationToken.None);
            var created = ToSubscription(result.Subscription, customer);
            if (created.Plan.Handle != planHandle)
            {
                throw InvalidResponse();
            }

            return new Enrollment(created, true);
        }
        catch (BillingException)
        {
            // The write may have succeeded even if its response was lost. Never blindly retry a POST.
            var recovered = await FindEnrollmentAsync(customer, planHandle, CancellationToken.None);
            if (recovered != null)
            {
                return new Enrollment(recovered, false);
            }

            throw;
        }
    }

    private async Task<Customer> GetOrCreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        var existing = await client.FindCustomerAsync(reference, token);
        if (existing != null)
        {
            return ValidateCustomer(existing.Customer, reference);
        }

        // Identity has no given/family name fields. Use a neutral display name, never parse the email address.
        var payload = new { customer = new { reference, email, first_name = "eShop", last_name = "Shopper" } };
        token.ThrowIfCancellationRequested();
        try
        {
            var created = await client.PostAsync<CustomerResponse>("customers.json", payload, CancellationToken.None);
            return ValidateCustomer(created.Customer, reference);
        }
        catch (BillingException)
        {
            var recovered = await client.FindCustomerAsync(reference, CancellationToken.None);
            if (recovered != null)
            {
                return ValidateCustomer(recovered.Customer, reference);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var result = await client.FindCustomerAsync(reference, cancellationToken);
        if (result == null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        return await ListAsync(ValidateCustomer(result.Customer, reference), cancellationToken);
    }

    private async Task<ShopperSubscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken token) =>
        (await ListAsync(customer, token)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<List<ShopperSubscription>> ListAsync(Customer customer, CancellationToken token)
    {
        var results = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", token);
        var subscriptions = new List<ShopperSubscription>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw InvalidResponse();
            // A component-only subscription has a null product. A product missing its
            // family is ambiguous, so do not treat that result as permission to enroll.
            if (subscription.Product == null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(subscription.Product.ProductFamily?.Handle))
            {
                throw InvalidResponse();
            }

            if (subscription.Product.ProductFamily.Handle == client.FamilyHandle)
            {
                subscriptions.Add(ToSubscription(subscription, customer));
            }
        }

        return subscriptions;
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private ShopperSubscription ToSubscription(Subscription? subscription, Customer customer)
    {
        if (subscription is not { Id: > 0 } || subscription.Customer != customer
            || subscription.Product?.ProductFamily?.Handle != client.FamilyHandle
            || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw InvalidResponse();
        }

        return new ShopperSubscription(subscription.Id, ToPlan(subscription.Product, subscription.Currency),
            subscription.State, subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Name) || string.IsNullOrWhiteSpace(product.Handle)
            || product.PriceInCents == null || product.Interval <= 0
            || string.IsNullOrWhiteSpace(product.IntervalUnit) || string.IsNullOrWhiteSpace(currency))
        {
            throw InvalidResponse();
        }

        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value, currency,
            product.Interval, product.IntervalUnit);
    }

    private static BillingException InvalidResponse() => new(BillingError.InvalidResponse);
}
