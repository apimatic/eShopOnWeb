using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using static Microsoft.eShopWeb.Infrastructure.Maxio.MaxioClient;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private readonly MaxioClient _client;

    public MaxioSubscriptionService(MaxioClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await _client.ReadSiteAsync(cancellationToken);
        var products = await _client.ListProductsAsync(cancellationToken);
        return products.Select(p => Plan(p, p.PriceInCents, site.Currency)).ToList();
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(cancellationToken);
        var product = products.Find(p => p.Handle == productHandle);
        if (product == null)
            return null;

        var customer = await GetOrCreateCustomerAsync(CustomerReference(userId), email, cancellationToken);
        var existing = await FindEnrollmentAsync(customer, product.Handle, cancellationToken);
        var enrollment = existing != null
            ? new Enrollment(existing, false)
            : await CreateEnrollmentAsync(customer, product, cancellationToken);

        // A concurrent signup may already be active while the first renewal is still being scheduled.
        for (var attempt = 0; attempt < 3 && AwaitingSchedule(enrollment.Subscription); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            var current = await _client.ReadSubscriptionAsync(enrollment.Subscription.Id, cancellationToken);
            if (current.Id != enrollment.Subscription.Id || current.Product?.Handle != product.Handle ||
                current.Product.ProductFamily?.Handle != _client.FamilyHandle)
                throw new MaxioException();

            enrollment = enrollment with { Subscription = Details(current, customer) };
        }
        return enrollment;
    }

    private static bool AwaitingSchedule(SubscriptionDetails subscription) =>
        subscription.State == "pending" ||
        (subscription.State == "active" && subscription.NextBillingDate == null);

    private async Task<Enrollment> CreateEnrollmentAsync(Customer customer, Product product, CancellationToken ct)
    {
        var site = await _client.ReadSiteAsync(ct);
        var collectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => "remittance",
            false => "invoice",
            null => throw new MaxioException()
        };

        // Maxio enforces unique references across instances, even if a response is lost after creation.
        var key = Encoding.UTF8.GetBytes($"{customer.Reference}:{product.Handle}");
        var reference = Convert.ToHexString(SHA256.HashData(key));
        try
        {
            var subscription = await _client.CreateSubscriptionAsync(customer.Id, product.Handle, reference,
                collectionMethod, ct);
            if (subscription.Reference != reference || subscription.Product?.Handle != product.Handle ||
                subscription.Product.ProductFamily?.Handle != _client.FamilyHandle)
                throw new MaxioException();

            return new Enrollment(Details(subscription, customer), true);
        }
        catch (MaxioException e) when (e.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            // A simultaneous signup may have won. Only treat a verified match as a successful replay.
            var existing = await FindEnrollmentAsync(customer, product.Handle, ct);
            if (existing == null)
                throw;

            return new Enrollment(existing, false);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId,
        CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<SubscriptionDetails>() : await ListAsync(customer, cancellationToken);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer> GetOrCreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await _client.FindCustomerAsync(reference, ct);
        if (customer != null)
            return customer;

        try
        {
            return await _client.CreateCustomerAsync(reference, email, ct);
        }
        catch (MaxioException e) when (e.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            customer = await _client.FindCustomerAsync(reference, ct);
            if (customer == null)
                throw;

            return customer;
        }
    }

    private async Task<SubscriptionDetails?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken ct)
    {
        var subscriptions = await ListAsync(customer, ct);
        return subscriptions.FirstOrDefault(s => s.Plan.Handle == handle);
    }

    private async Task<List<SubscriptionDetails>> ListAsync(Customer customer, CancellationToken ct)
    {
        var rows = await _client.ListSubscriptionsAsync(customer.Id, ct);
        var subscriptions = new List<SubscriptionDetails>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw new MaxioException();
            if (subscription.Product?.ProductFamily?.Handle == _client.FamilyHandle)
                subscriptions.Add(Details(subscription, customer));
        }
        return subscriptions;
    }

    private static SubscriptionDetails Details(Subscription subscription, Customer customer)
    {
        if (subscription.Customer != customer || subscription.Id <= 0 ||
            string.IsNullOrWhiteSpace(subscription.State) || subscription.Product == null)
            throw new MaxioException();

        var plan = Plan(subscription.Product, subscription.ProductPriceInCents, subscription.Currency);
        return new SubscriptionDetails(subscription.Id, plan, subscription.State, subscription.NextAssessmentAt);
    }

    private static SubscriptionPlan Plan(Product product, long? price, string currency)
    {
        if (price is null or < 0 || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit) ||
            string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(currency))
            throw new MaxioException();

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency,
            product.Interval, product.IntervalUnit);
    }
}
