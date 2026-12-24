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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;
    private readonly string _family;

    // Bound local lock memory independently of shopper count. Maxio's references
    // remain the uniqueness boundary across processes and restarts.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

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
        for (var page = 1; ; page++)
        {
            var rows = await _client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", cancellationToken);
            foreach (var row in rows)
            {
                var product = row?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product.ToPlan());
            }
            if (rows.Length < pageSize) return plans;
        }
    }

    public async Task<Enrollment> SubscribeAsync(BillingCustomer customer, string productHandle, CancellationToken cancellationToken)
    {
        // Validate against the same live catalog the shopper can browse before writing anything.
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingError.PlanUnavailable);

        var customerReference = CustomerReference(customer.UserId);
        var gate = Gates[(uint)customerReference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (response, _) = await _client.FindOrCreateAsync<CustomerResponse>("customers", customerReference,
                new { customer = new { reference = customerReference, customer.FirstName, customer.LastName, customer.Email } },
                cancellationToken);
            var owner = ValidateCustomer(response, customerReference);

            // Hash the compound key to keep the reference short even for long handles.
            var key = Encoding.UTF8.GetBytes($"{customerReference}\n{_family}\n{productHandle}");
            var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(key));
            var (result, created) = await _client.FindOrCreateAsync<SubscriptionResponse>("subscriptions", reference,
                new { subscription = new { reference, customerId = owner.Id, productHandle, paymentCollectionMethod = "remittance" } },
                cancellationToken);
            var subscription = result.Subscription;
            if (subscription?.Reference != reference || subscription.Product?.Handle != productHandle ||
                subscription.Product.ProductFamily?.Handle != _family)
                throw new BillingException(BillingError.InvalidResponse);

            return new Enrollment(subscription.ToSubscription(owner), created);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var response = await _client.LookupAsync<CustomerResponse>("customers", reference, cancellationToken);
        if (response == null) return Array.Empty<Subscription>();

        var owner = ValidateCustomer(response, reference);
        var rows = await _client.GetAsync<SubscriptionResponse[]>($"customers/{owner.Id}/subscriptions.json", cancellationToken);
        var subscriptions = new List<Subscription>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw new BillingException(BillingError.InvalidResponse);
            if (subscription.Product?.ProductFamily?.Handle == _family)
                subscriptions.Add(subscription.ToSubscription(owner));
        }
        return subscriptions;
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static Customer ValidateCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new BillingException(BillingError.InvalidResponse);
}
