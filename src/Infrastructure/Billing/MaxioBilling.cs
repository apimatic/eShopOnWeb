using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;
    private readonly MaxioLimits _limits;
    private readonly string _family;

    public MaxioBilling(HttpClient http, IOptions<MaxioOptions> options, MaxioLimits limits, ILogger<MaxioBilling> logger)
    {
        options.Value.ConfigureClient(http);
        _client = new MaxioClient(http, limits, logger);
        _limits = limits;
        _family = options.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        const int pageSize = 200;
        for (var page = 1; ; page++)
        {
            var rows = await _client.GetAsync<ProductResponse[]>($"products.json?page={page}&per_page={pageSize}", cancellationToken);
            foreach (var row in rows)
            {
                var product = row?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans.Add(product.ToPlan());
                }
            }
            if (rows.Length < pageSize)
            {
                return plans;
            }
        }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<ShopperSubscription>() : await ListForCustomerAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        // Serialize clicks locally, including concurrent requests for different plans by the same shopper.
        var gate = _limits.SignupFor(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(plan => plan.Handle == productHandle))
            {
                throw new BillingException(BillingFailure.UnknownPlan);
            }

            var reference = CustomerReference(userId);
            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);
            var history = await ListForCustomerAsync(customer, cancellationToken);
            var existing = FindEnrollment(history, productHandle);
            if (existing != null)
            {
                return new Enrollment(existing, false);
            }

            // The token is shared across hosts and retries. Maxio rejects repeats for 60 minutes;
            // the customer-scoped read above protects later retries without a local billing mirror.
            // A new signup after cancellation/expiry is a distinct operation, even inside that window.
            var previous = history.Where(s => s.Plan.Handle == productHandle).Max(s => (long?)s.Id);
            var token = Token($"subscription:{reference}:{productHandle}:{previous}");
            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = "remittance",
                    reference = token
                },
                uniqueness_token = token
            };
            try
            {
                var result = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var created = ToSubscription(result.Subscription, customer);
                if (created?.Plan.Handle != productHandle)
                {
                    throw InvalidResponse();
                }
                if (created.State == "failed_to_create")
                {
                    throw new BillingException(BillingFailure.Rejected);
                }
                return new Enrollment(created, true);
            }
            catch (BillingException)
            {
                // A timeout, conflict or lost response isn't proof that signup failed. Never replay a POST here.
                var recovered = FindEnrollment(await ListForCustomerAsync(customer, cancellationToken), productHandle);
                if (recovered == null)
                {
                    throw;
                }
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
        var result = await _client.LookupAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
        return result == null ? null : ValidateCustomer(result.Customer, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores no given/family names. Use the account alias and a neutral label, not caller-supplied identity.
        var body = new
        {
            customer = new { first_name = email.Split('@')[0], last_name = "Shopper", email, reference },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var result = await _client.PostAsync<CustomerResponse>("customers.json", body, ct);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (BillingException)
        {
            var recovered = await FindCustomerAsync(reference, ct);
            if (recovered == null)
            {
                throw;
            }
            return recovered;
        }
    }

    private static ShopperSubscription? FindEnrollment(IEnumerable<ShopperSubscription> history, string handle) =>
        history.FirstOrDefault(s => s.Plan.Handle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private async Task<IReadOnlyList<ShopperSubscription>> ListForCustomerAsync(Customer customer, CancellationToken ct)
    {
        var rows = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        return rows.Select(row => ToSubscription(row?.Subscription, customer)).OfType<ShopperSubscription>().ToList();
    }

    private ShopperSubscription? ToSubscription(Subscription? subscription, Customer customer)
    {
        if (subscription == null || subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) ||
            subscription.Customer?.Id != customer.Id ||
            (subscription.Customer.Reference != null && subscription.Customer.Reference != customer.Reference))
        {
            throw InvalidResponse();
        }
        // Component-only subscriptions have no product and aren't storefront plans.
        var product = subscription.Product;
        if (product != null && string.IsNullOrWhiteSpace(product.ProductFamily?.Handle))
        {
            throw InvalidResponse();
        }
        if (product == null || product.ProductFamily?.Handle != _family)
        {
            return null;
        }
        return new ShopperSubscription(subscription.Id, product.ToPlan(subscription.ProductPriceInCents),
            subscription.State, subscription.NextAssessmentAt, subscription.Currency);
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private static string CustomerReference(string userId) => $"eshop-{userId}";
    private static string Token(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private record CustomerResponse(Customer? Customer);
    private record Customer(long Id, string? Reference);
    private record SubscriptionResponse(Subscription? Subscription);
    private record Subscription(long Id, Customer? Customer, Product? Product, string State, long? ProductPriceInCents,
        DateTimeOffset? NextAssessmentAt, string? Currency);
    private record ProductResponse(Product? Product);
    private record Family(string Handle, DateTimeOffset? ArchivedAt);
    private record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        Family? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
    {
        public SubscriptionPlan ToPlan(long? subscribedPrice = null)
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || Interval < 1 || string.IsNullOrWhiteSpace(IntervalUnit))
            {
                throw InvalidResponse();
            }
            return new SubscriptionPlan(Handle, Name, subscribedPrice ?? PriceInCents ?? throw InvalidResponse(), Interval, IntervalUnit);
        }
    }
}
