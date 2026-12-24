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

public sealed class MaxioBilling(MaxioClient client, MaxioConcurrency limits) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(client.Family)}/products.json";
        var plans = new List<SubscriptionPlan>();
        for (int page = 1; ; page++)
        {
            var rows = await client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}&include_archived=false", cancellationToken);
            foreach (var row in rows)
            {
                var product = row?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ArchivedAt != null || product.ProductFamily?.ArchivedAt != null || product.RequireCreditCard ||
                    string.IsNullOrWhiteSpace(product.Handle) || !InFamily(product)) continue;

                plans.Add(product.ToPlan());
            }
            if (rows.Length < pageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(Reference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ListAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = limits.ForShopper(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Never pass an arbitrary site-wide product handle through to signup.
            var plans = await GetPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingFailure.UnknownPlan);

            var reference = Reference(userId);
            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);
            var existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
            if (existing != null) return new Enrollment(existing, false);

            try
            {
                var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", new
                {
                    subscription = new
                    {
                        customer_id = customer.Id,
                        product_handle = productHandle,
                        payment_collection_method = "remittance"
                    },
                    uniqueness_token = Token($"subscription:{customer.Id}:{productHandle}")
                }, cancellationToken);
                var subscription = result.Subscription;
                if (subscription?.Product?.Handle != productHandle || !InFamily(subscription.Product))
                    throw new BillingException(BillingFailure.InvalidResponse);

                return new Enrollment(subscription.ToSubscription(customer), true);
            }
            catch (BillingException ex) when (ShouldReconcile(ex))
            {
                var recovered = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
                if (recovered == null) throw;
                return new Enrollment(recovered, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await client.LookupAsync(reference, ct);
        if (customer != null && (customer.Id <= 0 || customer.Reference != reference))
            throw new BillingException(BillingFailure.InvalidResponse);
        return customer;
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        try
        {
            // Identity stores no given/family names. Use a neutral label for the two required fields.
            var result = await client.PostAsync<CustomerResponse>("customers.json", new
            {
                customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
                uniqueness_token = Token($"customer:{reference}")
            }, ct);
            if (result.Customer?.Reference != reference || result.Customer.Id <= 0)
                throw new BillingException(BillingFailure.InvalidResponse);
            return result.Customer;
        }
        catch (BillingException ex) when (ShouldReconcile(ex))
        {
            var recovered = await FindCustomerAsync(reference, ct);
            if (recovered == null) throw;
            return recovered;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListAsync(Customer customer, CancellationToken ct)
    {
        var rows = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<Subscription>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            if (subscription.Product != null && InFamily(subscription.Product))
                subscriptions.Add(subscription.ToSubscription(customer));
        }
        return subscriptions;
    }

    private async Task<Subscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ListAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private bool InFamily(Product product) => product.ProductFamily?.Handle == null || product.ProductFamily.Handle == client.Family;
    private static string Reference(string userId) => $"eshop-{userId}";

    // Maxio rejects repeated top-level tokens for 60 minutes, including across app instances.
    // A live customer subscription lookup, not the token window, handles later repeats.
    private static string Token(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static bool ShouldReconcile(BillingException ex) => ex.Failure is BillingFailure.Conflict or
        BillingFailure.Rejected or BillingFailure.Timeout or BillingFailure.InvalidResponse or BillingFailure.Unavailable;
}
