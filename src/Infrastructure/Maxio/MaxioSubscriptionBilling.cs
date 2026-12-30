using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;

    // Bound memory while coalescing concurrent signups for the same customer in this process.
    // Maxio's site-unique references also protect retries across processes and restarts.
    private static readonly SemaphoreSlim[] SignupLocks = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioSubscriptionBilling(MaxioClient client) => _client = client;

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(cancellationToken);
        return catalog.Plans;
    }

    private async Task<(Site Site, List<SubscriptionPlan> Plans)> GetCatalogAsync(CancellationToken token)
    {
        var response = await _client.GetAsync<SiteResponse>("site.json", token);
        if (string.IsNullOrWhiteSpace(response.Site?.Currency))
            throw new MaxioException("Missing billing currency.");

        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(_client.FamilyHandle)}/products.json";
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var items = await _client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", token);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw new MaxioException("Missing billing product.");
                if (product.ProductFamily?.Handle == _client.FamilyHandle && product.ArchivedAt == null
                    && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product.ToPlan(response.Site.Currency));
            }

            if (items.Length < pageSize)
                return (response.Site, plans);
        }
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ListAsync(customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(cancellationToken);
        if (!catalog.Plans.Any(p => p.Handle == productHandle))
            return null;

        var gate = SignupLocks[(uint)userId.GetHashCode() % SignupLocks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var reference = CustomerReference(userId);
            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);

            return await FindEnrollmentAsync(customer, productHandle, cancellationToken)
                ?? await CreateEnrollmentAsync(customer, productHandle, catalog.Site, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static bool IsPotentialConflict(MaxioException ex) =>
        ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict;

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        try
        {
            var result = await _client.GetAsync<CustomerResponse>(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", token);
            return VerifyCustomer(result, reference);
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // Identity stores email only. Maxio requires both name fields.
        var request = new { customer = new { firstName = "eShop", lastName = "Shopper", email, reference } };
        try
        {
            var result = await _client.PostAsync<CustomerResponse>("customers.json", request, token);
            return VerifyCustomer(result, reference);
        }
        catch (MaxioException ex) when (IsPotentialConflict(ex))
        {
            var winner = await FindCustomerAsync(reference, token);
            if (winner == null) throw;
            return winner;
        }
    }

    private static Customer VerifyCustomer(CustomerResponse result, string reference) =>
        result.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new MaxioException("Unexpected billing customer.");

    private async Task<Enrollment?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken token)
    {
        var subscriptions = await ListAsync(customer, token);
        var match = subscriptions.FirstOrDefault(s => s.Plan.Handle == handle);
        return match == null ? null : new Enrollment(match, false);
    }

    private async Task<Enrollment> CreateEnrollmentAsync(Customer customer, string productHandle, Site site,
        CancellationToken token)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{customer.Reference}:{productHandle}"));
        var request = new
        {
            subscription = new
            {
                customerId = customer.Id,
                productHandle,
                reference = Convert.ToHexString(key),
                // Paid plans require explicit invoice collection when no payment profile is supplied.
                paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };
        try
        {
            var result = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", request, token);
            var subscription = ReadSubscription(result, customer);
            if (subscription == null || subscription.Plan.Handle != productHandle)
                throw new MaxioException("Unexpected subscription product.");

            return new Enrollment(subscription, true);
        }
        catch (MaxioException ex) when (IsPotentialConflict(ex))
        {
            // A concurrent writer may have enrolled the customer. Never replay the POST blindly.
            var winner = await FindEnrollmentAsync(customer, productHandle, token);
            if (winner == null) throw;
            return winner;
        }
    }

    private async Task<List<Subscription>> ListAsync(Customer customer, CancellationToken token)
    {
        var items = await _client.GetAsync<SubscriptionResponse[]>(
            $"customers/{customer.Id}/subscriptions.json", token);
        return items.Select(item => ReadSubscription(item, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ReadSubscription(SubscriptionResponse response, Customer customer)
    {
        var item = response?.Subscription;
        if (item == null || item.Id <= 0 || item.Customer != customer || string.IsNullOrWhiteSpace(item.State))
            throw new MaxioException("Invalid subscription or owner.");

        // A customer can also have component-only subscriptions and products from other families.
        if (item.Product == null || item.Product.ProductFamily?.Handle != _client.FamilyHandle)
            return null;

        var plan = item.Product.ToPlan(item.Currency, item.ProductPriceInCents);
        return new Subscription(item.Id, plan, item.State, item.NextAssessmentAt ?? item.CurrentPeriodEndsAt);
    }

    private record SiteResponse(Site Site);
    private record Site(string Currency, bool RelationshipInvoicingEnabled);
    private record CustomerResponse(Customer Customer);
    private record Customer(long Id, string Reference);
    private record ProductResponse(Product Product);
    private record Family(string Handle);
    private record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        Family ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
    {
        internal SubscriptionPlan ToPlan(string currency, long? subscribedPrice = null)
        {
            var amount = subscribedPrice ?? PriceInCents;
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || amount is null or < 0
                || string.IsNullOrWhiteSpace(currency) || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
                throw new MaxioException("Invalid subscription plan.");

            return new SubscriptionPlan(Handle, Name, amount.Value, currency, Interval, IntervalUnit);
        }
    }
    private record SubscriptionResponse(BillingSubscription Subscription);
    private record BillingSubscription(long Id, Customer Customer, Product? Product, string State,
        long? ProductPriceInCents, string Currency, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
}
