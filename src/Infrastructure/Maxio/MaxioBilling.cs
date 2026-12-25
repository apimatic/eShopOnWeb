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
    // Bound memory independently of shopper count. Remote references and tokens also protect across hosts.
    private readonly SemaphoreSlim[] _signupLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioBilling(MaxioClient client, IOptions<MaxioOptions> options)
    {
        _client = client;
        _family = options.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        for (int page = 1; ; page++)
        {
            var items = await _client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", cancellationToken);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.Upstream);
                if (product.ArchivedAt == null && product.ProductFamily?.ArchivedAt == null
                    && product.ProductFamily?.Handle == _family && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product.ToPlan());
            }
            if (items.Length < pageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _client.LookupAsync(userId, cancellationToken);
        return customer == null ? Array.Empty<Subscription>()
            : await ListForCustomerAsync(customer.RequireOwner(userId), cancellationToken);
    }

    private async Task<IReadOnlyList<Subscription>> ListForCustomerAsync(Customer owner, CancellationToken token)
    {
        var items = await _client.GetAsync<SubscriptionResponse[]>($"customers/{owner.Id}/subscriptions.json", token);
        var subscriptions = new List<Subscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingFailure.Upstream);
            // A Maxio account can also have component-only subscriptions or products from other families.
            if (subscription.Product == null) continue;
            if (subscription.Product.ProductFamily == null) throw new BillingException(BillingFailure.Upstream);
            if (subscription.Product.ProductFamily.Handle == _family)
                subscriptions.Add(subscription.ToSubscription(owner));
        }
        return subscriptions;
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = _signupLocks[(uint)userId.GetHashCode() % _signupLocks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle)) return null;

            var owner = await EnsureCustomerAsync(userId, email, cancellationToken);
            var existing = await FindAsync(owner, productHandle, cancellationToken);
            if (existing != null) return new Enrollment(existing, false);

            var reference = Token($"subscription:{userId}:{productHandle}");
            var body = new
            {
                subscription = new
                {
                    customer_id = owner.Id,
                    product_handle = productHandle,
                    reference,
                    payment_collection_method = "remittance"
                },
                uniqueness_token = reference
            };
            try
            {
                var created = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                if (created.Subscription is not { Id: > 0 } signup) throw new BillingException(BillingFailure.Upstream);
                var read = await _client.GetAsync<SubscriptionResponse>($"subscriptions/{signup.Id}.json", cancellationToken);
                if (read.Subscription?.Id != signup.Id || read.Subscription.Product?.Handle != productHandle
                    || read.Subscription.Product.ProductFamily?.Handle != _family)
                    throw new BillingException(BillingFailure.Upstream);
                return new Enrollment(read.Subscription.ToSubscription(owner), true);
            }
            catch (BillingException ex) when (ex.Failure != BillingFailure.Unavailable)
            {
                // A conflict or lost response is not proof of either success or failure. Never replay the POST.
                existing = await FindAsync(owner, productHandle, cancellationToken);
                if (existing != null) return new Enrollment(existing, false);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Subscription?> FindAsync(Customer owner, string handle, CancellationToken token) =>
        (await ListForCustomerAsync(owner, token)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<Customer> EnsureCustomerAsync(string userId, string email, CancellationToken token)
    {
        var existing = await _client.LookupAsync(userId, token);
        if (existing != null) return existing.RequireOwner(userId);

        // Identity has no personal name fields. Use an account label for the required billing names.
        var body = new
        {
            customer = new { reference = userId, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{userId}")
        };
        try
        {
            var created = await _client.PostAsync<CustomerResponse>("customers.json", body, token);
            return created.RequireOwner(userId);
        }
        catch (BillingException ex) when (ex.Failure != BillingFailure.Unavailable)
        {
            var recovered = await _client.LookupAsync(userId, token);
            if (recovered == null) throw;
            return recovered.RequireOwner(userId);
        }
    }

    private static string Token(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
