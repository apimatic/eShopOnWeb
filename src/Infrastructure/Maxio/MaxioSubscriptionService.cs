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

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private readonly MaxioClient _client;
    private readonly MaxioConcurrency _limits;
    private readonly string _family;

    public MaxioSubscriptionService(MaxioClient client, MaxioConcurrency limits, IOptions<MaxioOptions> options)
    {
        _client = client;
        _limits = limits;
        _family = options.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await AvailableProductsAsync(cancellationToken);
        var site = await _client.GetAsync<SiteResponse>("site.json", cancellationToken);
        return products.Select(p => p.ToPlan(p.PriceInCents, site.Site?.Currency)).ToList();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<ShopperSubscription>() : await SubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = _limits.EnrollmentFor(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var products = await AvailableProductsAsync(cancellationToken);
            if (!products.Any(p => p.Handle == productHandle))
                throw new BillingException(BillingFailure.UnknownPlan);

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var history = await SubscriptionsAsync(customer, cancellationToken);
            var existing = Current(history, productHandle);
            if (existing != null)
                return new Enrollment(existing, false);

            // The same logical signup gets the same token across processes and after a lost response.
            // A completed lifecycle permits a new signup with a different token.
            var previousId = history.Where(s => s.Plan.ProductHandle == productHandle).Max(s => (long?)s.Id);
            var token = Token($"subscription:{customer.Id}:{productHandle}:{previousId}");
            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = "remittance",
                    reference = $"eshop-{token}"
                },
                uniqueness_token = token
            };

            try
            {
                var response = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var created = ToSubscription(response.Subscription, customer);
                if (created.Plan.ProductHandle != productHandle)
                    throw new BillingException(BillingFailure.InvalidResponse);
                return new Enrollment(created, true);
            }
            catch (BillingException ex) when (ex.Failure is BillingFailure.InProgress or BillingFailure.Rejected)
            {
                // A conflict alone does not prove that the other request succeeded.
                var winner = Current(await SubscriptionsAsync(customer, cancellationToken), productHandle);
                if (winner == null) throw;
                return new Enrollment(winner, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static ShopperSubscription? Current(IReadOnlyList<ShopperSubscription> history, string handle) =>
        history.FirstOrDefault(s => s.Plan.ProductHandle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string value) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16)).ToString();

    private async Task<List<Product>> AvailableProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        for (var page = 1; ; page++)
        {
            var rows = await _client.GetAsync<ProductResponse[]>(
                $"{path}?page={page}&per_page={pageSize}&include_archived=false", ct);
            foreach (var row in rows)
            {
                var product = row?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    products.Add(product);
            }

            if (rows.Length < pageSize)
                return products;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await _client.LookupAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
        return response == null ? null : ValidateCustomer(response.Customer, reference);
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null)
            return existing;

        // Identity stores email only. Maxio requires both name fields.
        var body = new
        {
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var response = await _client.PostAsync<CustomerResponse>("customers.json", body, ct);
            return ValidateCustomer(response.Customer, reference);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.InProgress or BillingFailure.Rejected)
        {
            var winner = await FindCustomerAsync(reference, ct);
            if (winner == null) throw;
            return winner;
        }
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<IReadOnlyList<ShopperSubscription>> SubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var rows = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var result = new List<ShopperSubscription>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            if (subscription.Product?.ProductFamily?.Handle == _family)
                result.Add(ToSubscription(subscription, customer));
        }
        return result;
    }

    private ShopperSubscription ToSubscription(Subscription? subscription, Customer customer)
    {
        if (subscription is not { Id: > 0 } || subscription.Customer?.Id != customer.Id ||
            subscription.Customer.Reference != customer.Reference || subscription.Product?.ProductFamily?.Handle != _family ||
            string.IsNullOrWhiteSpace(subscription.State))
            throw new BillingException(BillingFailure.InvalidResponse);

        var plan = subscription.Product.ToPlan(subscription.ProductPriceInCents, subscription.Currency);
        return new ShopperSubscription(subscription.Id, plan, subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private record SiteResponse(Site? Site);
    private record Site(string? Currency);
    private record CustomerResponse(Customer? Customer);
    private record Customer(long Id, string? Reference);
    private record SubscriptionResponse(Subscription? Subscription);
    private record Subscription(long Id, Customer? Customer, Product? Product, long? ProductPriceInCents,
        string? Currency, string? State, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
    private record ProductResponse(Product? Product);
    private record Family(string? Handle, DateTimeOffset? ArchivedAt);
    private record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        bool RequireCreditCard, DateTimeOffset? ArchivedAt, Family? ProductFamily)
    {
        public SubscriptionPlan ToPlan(long? price, string? currency)
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price == null ||
                string.IsNullOrWhiteSpace(currency) || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
                throw new BillingException(BillingFailure.InvalidResponse);

            return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
        }
    }
}
