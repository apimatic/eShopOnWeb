using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using static Microsoft.eShopWeb.Infrastructure.Maxio.MaxioClient;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private readonly MaxioClient _client;
    private readonly EnrollmentLock _enrollmentLock;

    public MaxioSubscriptionService(MaxioClient client, EnrollmentLock enrollmentLock)
    {
        _client = client;
        _enrollmentLock = enrollmentLock;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var products = await _client.ListProductsAsync(ct);
        return products.Where(p => p.ArchivedAt == null && !p.RequireCreditCard &&
                p.ProductFamily?.ArchivedAt == null && InFamily(p) && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => Plan(p, p.PriceInCents)).ToList();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userId), ct);
        if (customer == null)
            return Array.Empty<ShopperSubscription>();

        var subscriptions = await ReadSubscriptionsAsync(customer, ct);
        return subscriptions.Where(s => s.Product is { Handle: not null } && InFamily(s.Product))
            .Select(ToShopperSubscription).ToList();
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var plans = await ListPlansAsync(ct);
        if (!plans.Any(p => p.ProductHandle == productHandle))
            return null;

        var reference = CustomerReference(userId);
        await using var lease = await _enrollmentLock.AcquireAsync(reference, ct);
        var customer = await EnsureCustomerAsync(reference, email, ct);

        // Card-free plans still incur a balance. Use recurring invoices for manual payment.
        var request = new CreateSubscription(customer.Id, productHandle, $"{reference}-{productHandle}", "remittance");

        var existing = await FindExistingAsync(customer, request, ct);
        if (existing != null)
            return new Enrollment(existing, false);

        Subscription created;
        try
        {
            created = await _client.CreateSubscriptionAsync(request, ct);
        }
        catch (MaxioException)
        {
            // A concurrent writer may have won, or Maxio may have committed before a timeout.
            // Reconcile from Maxio instead of retrying a potentially billable POST.
            existing = await FindExistingAsync(customer, request, ct);
            if (existing != null)
                return new Enrollment(existing, false);

            throw;
        }

        VerifyOwner(created, customer);
        if (created.Product?.Handle != productHandle || !InFamily(created.Product))
            throw InvalidResponse();

        return new Enrollment(ToShopperSubscription(created), true);
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await _client.FindCustomerAsync(reference, ct);
        if (customer != null)
            return customer;

        try
        {
            return await _client.CreateCustomerAsync(reference, email, ct);
        }
        catch (MaxioException)
        {
            customer = await _client.FindCustomerAsync(reference, ct);
            if (customer != null)
                return customer;

            throw;
        }
    }

    private async Task<ShopperSubscription?> FindExistingAsync(Customer customer, CreateSubscription request, CancellationToken ct)
    {
        var subscriptions = await ReadSubscriptionsAsync(customer, ct);
        var match = subscriptions.FirstOrDefault(s => s.Product?.Handle == request.ProductHandle &&
            s.State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended"));
        if (match?.Product != null && InFamily(match.Product))
            return ToShopperSubscription(match);

        // A terminated or migrated enrollment must not be silently restarted.
        if (match != null || subscriptions.Any(s => s.Reference == request.Reference))
            throw new MaxioException(MaxioFailure.Conflict);

        return null;
    }

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var responses = await _client.ListSubscriptionsAsync(customer.Id, ct);
        var subscriptions = new List<Subscription>();
        foreach (var response in responses)
        {
            var subscription = response?.Subscription ?? throw InvalidResponse();
            VerifyOwner(subscription, customer);
            subscriptions.Add(subscription);
        }
        return subscriptions;
    }

    private static void VerifyOwner(Subscription subscription, Customer customer)
    {
        if (subscription.Customer?.Id != customer.Id ||
            (subscription.Customer.Reference != null && subscription.Customer.Reference != customer.Reference))
            throw InvalidResponse();
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private bool InFamily(Product product) => product.ProductFamily?.Handle == _client.Family;

    private static SubscriptionPlan Plan(Product p, long? price)
    {
        if (string.IsNullOrWhiteSpace(p.Handle) || string.IsNullOrWhiteSpace(p.Name) ||
            price == null || p.Interval <= 0 || string.IsNullOrWhiteSpace(p.IntervalUnit))
            throw InvalidResponse();

        return new SubscriptionPlan(p.Handle, p.Name, price.Value, p.Interval, p.IntervalUnit);
    }

    private static ShopperSubscription ToShopperSubscription(Subscription s)
    {
        if (s.Id <= 0 || s.Product == null || string.IsNullOrWhiteSpace(s.State) || string.IsNullOrWhiteSpace(s.Currency))
            throw InvalidResponse();

        // A grandfathered subscription's recurring price can differ from today's catalog.
        var plan = Plan(s.Product, s.ProductPriceInCents ?? s.Product.PriceInCents);
        return new ShopperSubscription(s.Id, plan, s.Currency, s.State, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
    }
}
