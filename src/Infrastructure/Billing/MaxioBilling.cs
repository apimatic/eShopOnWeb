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
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.ListProductsAsync(page, cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException();
                if (product.ArchivedAt != null || product.ProductFamily?.ArchivedAt != null ||
                    (product.ProductFamily != null && product.ProductFamily.Handle != client.Family) ||
                    string.IsNullOrWhiteSpace(product.Handle) || product.RequireCreditCard ||
                    product.RequireBillingAddress || product.RequireShippingAddress) continue;

                plans.Add(ToPlan(product));
            }
            if (products.Length < MaxioClient.PageSize) return plans;
        }
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        // Validate against the same current, family-scoped catalog the shopper sees, before any writes.
        var plans = await GetPlansAsync(cancellationToken);
        if (!plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingFailure.UnknownPlan);

        var reference = CustomerReference(userId);
        return await EnrollmentLock.RunAsync(identity, reference, async () =>
        {
            var customer = await LookupAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);
            var existing = await FindPlanAsync(customer, productHandle, cancellationToken);
            if (existing != null) return new Enrollment(existing, false);

            // Stable across retries, processes and catalog reseeds. Do not assume Maxio
            // enforces subscription reference uniqueness or supports an idempotency header.
            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}:{client.Family}:{productHandle}"));
            try
            {
                var response = await client.CreateSubscriptionAsync(customer.Id, productHandle,
                    Convert.ToHexString(key), cancellationToken);
                var subscription = ToSubscription(response, customer);
                if (subscription?.Plan.Handle != productHandle) throw new BillingException();
                return new Enrollment(subscription, true);
            }
            catch (BillingException)
            {
                // A lost response or concurrent signup can leave a successful write behind.
                // Reconcile by reading; never blindly retry a billing POST.
                var recovered = await FindPlanAsync(customer, productHandle, cancellationToken);
                if (recovered == null) throw;
                return new Enrollment(recovered, false);
            }
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await LookupAsync(CustomerReference(userId), cancellationToken);
        if (customer == null) return Array.Empty<Subscription>();
        return await ListAsync(customer, cancellationToken);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer?> LookupAsync(string reference, CancellationToken ct)
    {
        var customer = await client.LookupCustomerAsync(reference, ct);
        if (customer != null && (customer.Id <= 0 || customer.Reference != reference)) throw new BillingException();
        return customer;
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        try
        {
            var customer = (await client.CreateCustomerAsync(reference, email, ct)).Customer;
            if (customer is not { Id: > 0 } || customer.Reference != reference) throw new BillingException();
            return customer;
        }
        catch (BillingException)
        {
            // Maxio enforces a unique customer reference, not a unique email.
            var recovered = await LookupAsync(reference, ct);
            if (recovered == null) throw;
            return recovered;
        }
    }

    private async Task<Subscription?> FindPlanAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ListAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<Subscription[]> ListAsync(Customer customer, CancellationToken ct) =>
        (await client.ListSubscriptionsAsync(customer.Id, ct))
            .Select(item => ToSubscription(item, customer)).OfType<Subscription>().ToArray();

    private Subscription? ToSubscription(SubscriptionResponse? response, Customer owner)
    {
        var s = response?.Subscription ?? throw new BillingException();
        if (s.Customer?.Id != owner.Id || (s.Customer.Reference != null && s.Customer.Reference != owner.Reference))
            throw new BillingException();

        // The new Maxio Catalog also permits productless subscriptions.
        if (s.Product == null) return null;
        // Never treat an incomplete response as proof that no matching plan exists.
        if (string.IsNullOrWhiteSpace(s.Product.ProductFamily?.Handle)) throw new BillingException();
        if (s.Product.ProductFamily.Handle != client.Family) return null;
        if (s.Id <= 0 || string.IsNullOrWhiteSpace(s.State) || string.IsNullOrWhiteSpace(s.Currency))
            throw new BillingException();
        return new Subscription(s.Id, ToPlan(s.Product), s.Currency, s.State, s.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents == null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException();
        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value, product.Interval, product.IntervalUnit);
    }
}
