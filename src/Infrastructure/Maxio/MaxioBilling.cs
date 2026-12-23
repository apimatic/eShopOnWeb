using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling : ISubscriptionBilling
{
    // Bounded lock striping serializes local double-clicks without retaining user IDs.
    private static readonly SemaphoreSlim[] _locks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioClient _client;
    private readonly string? _family;

    public MaxioBilling(MaxioClient client, IOptions<MaxioOptions> options)
    {
        _client = client;
        _family = options.Value.ProductFamilyHandle;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await AvailableProductsAsync(cancellationToken);
        var site = await _client.GetSiteAsync(cancellationToken);
        return products.Select(p => new SubscriptionPlan(p.Handle!, p.Name!, p.PriceInCents!.Value,
            site.Currency, p.Interval, p.IntervalUnit!)).ToList();
    }

    private async Task<List<Product>> AvailableProductsAsync(CancellationToken ct)
    {
        var products = await _client.GetProductsAsync(ct);
        return products.Where(p => p.ProductFamily?.Handle == _family && p.ProductFamily?.ArchivedAt == null
            && p.ArchivedAt == null && !p.RequireCreditCard && !string.IsNullOrWhiteSpace(p.Handle)
            && !string.IsNullOrWhiteSpace(p.Name) && p.PriceInCents.HasValue
            && p.Interval > 0 && !string.IsNullOrWhiteSpace(p.IntervalUnit)).ToList();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> GetSubscriptionsAsync(string userId,
        CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null)
            return Array.Empty<ShopperSubscription>();

        return await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string planHandle,
        CancellationToken cancellationToken)
    {
        var gate = _locks[(uint)userId.GetHashCode() % _locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var products = await AvailableProductsAsync(cancellationToken);
            if (!products.Any(p => p.Handle == planHandle))
                throw new BillingException(BillingError.UnknownPlan);

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var subscriptions = await ReadSubscriptionsAsync(customer, cancellationToken);
            var existing = subscriptions.FirstOrDefault(s => s.PlanHandle == planHandle && !HasEnded(s));
            if (existing != null)
                return new Enrollment(existing, false);

            var previous = subscriptions.Where(s => s.PlanHandle == planHandle).Max(s => (long?)s.Id);
            return await EnrollAsync(customer, planHandle, previous, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Enrollment> EnrollAsync(Customer customer, string planHandle, long? previous, CancellationToken ct)
    {
        // All callers racing for this enrollment submit the same Maxio reference.
        // A fresh enrollment is possible after the previous one ends.
        var reference = $"eshop-{customer.Id}-{planHandle}-{previous ?? 0}";
        var site = await _client.GetSiteAsync(ct);
        var method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var request = new CreateSubscription(customer.Id, planHandle, reference, method);
        try
        {
            var created = await _client.CreateSubscriptionAsync(request, ct);
            if (created.Product?.Handle != planHandle || created.Reference != reference)
                throw new BillingException(BillingError.InvalidResponse);

            return new Enrollment(ToSubscription(created, customer), true);
        }
        catch (BillingException)
        {
            // A concurrent request may have won, or Maxio committed before the connection failed.
            // Read back the outcome instead of issuing a second POST.
            var current = await ReadSubscriptionsAsync(customer, ct);
            var match = current.FirstOrDefault(s => s.PlanHandle == planHandle && !HasEnded(s));
            if (match == null)
                throw;
            return new Enrollment(match, false);
        }
    }

    private static bool HasEnded(ShopperSubscription subscription) =>
        subscription.State is "canceled" or "expired" or "failed_to_create";

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await _client.FindCustomerAsync(reference, ct);
        if (existing != null)
            return existing;

        try
        {
            // ApplicationUser stores an email but no first or last name. Maxio requires both.
            return await _client.CreateCustomerAsync(new CreateCustomer(reference, email, "eShop", "Shopper"), ct);
        }
        catch (BillingException)
        {
            var customer = await _client.FindCustomerAsync(reference, ct);
            if (customer == null)
                throw;
            return customer;
        }
    }

    private async Task<List<ShopperSubscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var items = await _client.GetSubscriptionsAsync(customer.Id, ct);
        var subscriptions = new List<ShopperSubscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingError.InvalidResponse);
            // Maxio also supports productless, component-only subscriptions.
            if (subscription.Product?.ProductFamily?.Handle == _family)
                subscriptions.Add(ToSubscription(subscription, customer));
        }
        return subscriptions;
    }

    private ShopperSubscription ToSubscription(Subscription subscription, Customer customer)
    {
        var product = subscription.Product;
        if (subscription.Id <= 0 || subscription.Customer?.Id != customer.Id
            || subscription.Customer.Reference != customer.Reference
            || product == null || product.ProductFamily?.Handle != _family
            || string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
            || string.IsNullOrWhiteSpace(product.IntervalUnit) || product.Interval <= 0
            || string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency)
            || !subscription.ProductPriceInCents.HasValue)
            throw new BillingException(BillingError.InvalidResponse);

        return new ShopperSubscription(subscription.Id, product.Handle, product.Name,
            subscription.ProductPriceInCents.Value, subscription.Currency, product.Interval, product.IntervalUnit,
            subscription.State, subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }
}
