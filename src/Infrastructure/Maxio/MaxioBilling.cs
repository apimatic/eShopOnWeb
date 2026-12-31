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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private const int PageSize = 200;
    private readonly MaxioClient _client;
    private readonly string _family;
    private readonly AppIdentityDbContext _identity;

    public MaxioBilling(HttpClient http, IOptions<MaxioOptions> options,
        AppIdentityDbContext identity, ILogger<MaxioBilling> logger)
    {
        _client = new MaxioClient(http, options.Value, logger);
        _family = options.Value.ProductFamilyHandle;
        _identity = identity;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        (await ReadCatalogAsync(cancellationToken)).Plans;

    private async Task<(Site Site, List<SubscriptionPlan> Plans)> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        var site = (await _client.ReadSiteAsync(cancellationToken)).Site;
        if (string.IsNullOrWhiteSpace(site?.Currency)) throw InvalidResponse();

        for (int page = 1; ; page++)
        {
            var products = await _client.ListProductsAsync(page, PageSize, cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle != _family || product.ProductFamily.ArchivedAt != null ||
                    product.ArchivedAt != null || string.IsNullOrWhiteSpace(product.Handle) ||
                    product.RequireCreditCard || product.RequireShippingAddress)
                    continue;

                plans.Add(ToPlan(product, product.PriceInCents, site.Currency));
            }

            if (products.Length < PageSize) return (site, plans);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId,
        CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null) return Array.Empty<SubscriptionDetails>();
        return await ReadAccountAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        // Re-validate against the live family before creating anything, including a customer.
        var (site, plans) = await ReadCatalogAsync(cancellationToken);
        if (!plans.Any(p => p.Handle == productHandle))
            throw new BillingException(BillingFailure.PlanUnavailable);

        var reference = CustomerReference(userId);
        await using var guard = await EnrollmentLock.AcquireAsync(_identity, reference, cancellationToken);
        var customer = await FindCustomerAsync(reference, cancellationToken)
            ?? await CreateCustomerAsync(reference, email, cancellationToken);

        var history = await ReadAccountAsync(customer, cancellationToken);
        var existing = FindEnrollment(history, productHandle);
        if (existing != null) return new Enrollment(existing, false);

        // A new signup after cancellation needs a fresh reference, while retries need the same one.
        var previousId = history.Where(s => s.Plan.Handle == productHandle).Max(s => (long?)s.Id);
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}:{_family}:{productHandle}:{previousId}"));
        // Collection-Method.yaml: invoice the balance instead of attempting a card payment.
        var collection = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var request = new CreateSubscription(customer.Id, productHandle, "eshop-" + Convert.ToHexString(key), collection);
        try
        {
            var result = await _client.CreateSubscriptionAsync(request, cancellationToken);
            var subscription = ToDetails(result.Subscription, customer);
            if (subscription.Plan.Handle != productHandle) throw InvalidResponse();
            return new Enrollment(subscription, true);
        }
        catch (BillingException)
        {
            // A validation race or dropped response can hide a committed signup. Never retry a POST.
            existing = FindEnrollment(await ReadAccountAsync(customer, cancellationToken), productHandle);
            if (existing == null) throw;
            return new Enrollment(existing, false);
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await _client.FindCustomerAsync(reference, ct);
        return response == null ? null : VerifyCustomer(response.Customer, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has an email but no personal name fields. Maxio requires both names.
        var request = new CreateCustomer(reference, email, "eShop", "Shopper");
        try
        {
            var response = await _client.CreateCustomerAsync(request, ct);
            return VerifyCustomer(response.Customer, reference);
        }
        catch (BillingException)
        {
            var customer = await FindCustomerAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private static Customer VerifyCustomer(Customer customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private static SubscriptionDetails? FindEnrollment(IEnumerable<SubscriptionDetails> account, string handle) =>
        account.FirstOrDefault(s => s.Plan.Handle == handle && !HasEnded(s.State));

    private static bool HasEnded(string state) =>
        state is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    private async Task<List<SubscriptionDetails>> ReadAccountAsync(Customer customer, CancellationToken ct)
    {
        var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, ct);
        var account = new List<SubscriptionDetails>();
        foreach (var item in subscriptions)
        {
            var subscription = item?.Subscription ?? throw InvalidResponse();
            // A component-only subscription can legitimately have no product.
            if (subscription.Product == null) continue;
            var family = subscription.Product.ProductFamily?.Handle;
            if (string.IsNullOrWhiteSpace(family)) throw InvalidResponse();
            if (family != _family) continue;
            account.Add(ToDetails(subscription, customer));
        }
        return account;
    }

    private SubscriptionDetails ToDetails(Subscription subscription, Customer customer)
    {
        if (subscription == null || subscription.Id <= 0 || subscription.Customer?.Id != customer.Id ||
            subscription.Customer.Reference != customer.Reference || subscription.Product?.ProductFamily?.Handle != _family ||
            string.IsNullOrWhiteSpace(subscription.State)) throw InvalidResponse();

        var product = subscription.Product;
        var plan = ToPlan(product, subscription.ProductPriceInCents ?? product.PriceInCents, subscription.Currency);
        var next = HasEnded(subscription.State) ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;
        return new SubscriptionDetails(subscription.Id, plan, subscription.State, next);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price == null || string.IsNullOrWhiteSpace(currency) || product.Interval <= 0 ||
            string.IsNullOrWhiteSpace(product.IntervalUnit)) throw InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency,
            product.Interval, product.IntervalUnit);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
