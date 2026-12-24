using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionService(MaxioClient client, EnrollmentGate gate) : ISubscriptionService
{
    private static string CustomerReference(string userId) => $"eshop-{userId}";

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await client.GetProductsAsync(cancellationToken);
        var currency = await client.GetCurrencyAsync(cancellationToken);
        return products.Where(IsAvailable).Select(p => Plan(p, currency)).ToList();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null) return Array.Empty<SubscriptionDetails>();
        return await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string planHandle, CancellationToken cancellationToken)
    {
        var products = await client.GetProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(p => p.Handle == planHandle && IsAvailable(p))
            ?? throw new BillingException(BillingFailure.UnknownPlan);
        ValidateProduct(product);

        return await gate.RunAsync(userId, async () =>
        {
            var reference = CustomerReference(userId);
            var customer = await GetOrCreateCustomerAsync(reference, email, cancellationToken);
            var existing = await FindEnrollmentAsync(customer, planHandle, cancellationToken);
            if (existing != null) return new Enrollment(existing, false);

            var request = new CreateSubscription(customer.Id, planHandle, $"{reference}-{planHandle}");
            try
            {
                // Once sent, keep the gate until the provider responds or the HTTP
                // timeout expires, even if the shopper disconnects and clicks again.
                cancellationToken.ThrowIfCancellationRequested();
                var subscription = await client.CreateSubscriptionAsync(request, CancellationToken.None);
                if (subscription.Reference != request.Reference || subscription.Product?.Handle != planHandle
                    || subscription.Product.ProductFamily?.Handle != client.FamilyHandle)
                    throw new BillingException(BillingFailure.InvalidResponse);

                return new Enrollment(Details(subscription, customer), true);
            }
            catch (BillingException ex) when (CouldHaveCommitted(ex))
            {
                // A competing request may have won, or Maxio committed but the
                // response was lost. Reconcile by reading, never replay the POST.
                existing = await FindEnrollmentAsync(customer, planHandle, cancellationToken);
                if (existing == null) throw;
                return new Enrollment(existing, false);
            }
        }, cancellationToken);
    }

    private async Task<Customer> GetOrCreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await client.FindCustomerAsync(reference, ct);
        if (customer != null) return customer;

        // ApplicationUser has no given name or surname; Maxio requires both.
        var request = new CreateCustomer(email.Split('@')[0], "Shopper", email, reference);
        try
        {
            return await client.CreateCustomerAsync(request, ct);
        }
        catch (BillingException ex) when (CouldHaveCommitted(ex))
        {
            customer = await client.FindCustomerAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private static bool CouldHaveCommitted(BillingException ex) =>
        ex.Failure is BillingFailure.Rejected or BillingFailure.Unavailable;

    private async Task<SubscriptionDetails?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ReadSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<List<SubscriptionDetails>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var subscriptions = await client.GetSubscriptionsAsync(customer.Id, ct);
        var result = new List<SubscriptionDetails>();
        foreach (var item in subscriptions)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            // Maxio also supports productless subscriptions and other product families.
            if (subscription.Product?.ProductFamily?.Handle == client.FamilyHandle)
                result.Add(Details(subscription, customer));
        }
        return result;
    }

    private bool IsAvailable(Product product) => product.ProductFamily?.Handle == client.FamilyHandle
        && product.ProductFamily.ArchivedAt == null && product.ArchivedAt == null
        && !string.IsNullOrWhiteSpace(product.Handle) && !product.RequireCreditCard
        && !product.RequireBillingAddress && !product.RequireShippingAddress;

    private static SubscriptionDetails Details(Subscription subscription, Customer customer)
    {
        if (subscription.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference
            || subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || subscription.Product == null)
            throw new BillingException(BillingFailure.InvalidResponse);

        return new SubscriptionDetails(subscription.Id, Plan(subscription.Product, subscription.Currency),
            subscription.State, subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan Plan(Product product, string currency)
    {
        ValidateProduct(product);
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(BillingFailure.InvalidResponse);
        return new SubscriptionPlan(product.Handle!, product.Name, product.PriceInCents!.Value, currency,
            product.Interval, product.IntervalUnit);
    }

    private static void ValidateProduct(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
            || product.PriceInCents == null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);
    }
}
