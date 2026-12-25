using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

internal sealed class MaxioSubscriptionBilling(MaxioClient client, IOptions<MaxioOptions> settings,
    IHostEnvironment environment, ILogger<MaxioSubscriptionBilling> logger) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await ReadSiteAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();
        await foreach (var item in client.ListProductsAsync(settings.Value.ProductFamilyHandle!, cancellationToken))
        {
            if (AvailableProduct(item) is { } product)
            {
                plans.Add(new SubscriptionPlan(product.Handle!, product.Name, product.PriceInCents!.Value,
                    site.Currency, product.Interval, product.IntervalUnit));
            }
        }

        return plans;
    }

    public async Task<SubscriptionEnrollment?> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken)
    {
        await ReadSiteAsync(cancellationToken);
        var family = settings.Value.ProductFamilyHandle!;
        var customerReference = Reference("customer", shopper.Id);
        var subscriptionReference = Reference("subscription", shopper.Id, family, planHandle);
        var customer = await FindCustomerAsync(customerReference, cancellationToken);
        if (customer is not null && await client.FindSubscriptionAsync(subscriptionReference, cancellationToken) is { } existing)
        {
            return await ConfirmEnrollmentAsync(existing, customer.Id, subscriptionReference, created: false, cancellationToken);
        }

        // Resolve the shopper's handle inside the configured family before making any writes.
        var product = await FindPlanAsync(family, planHandle, cancellationToken);
        if (product is null)
        {
            return null;
        }

        customer ??= await CreateCustomerAsync(shopper, customerReference, cancellationToken);
        var created = await client.CreateSubscriptionAsync(product.Id, customer.Id, subscriptionReference, cancellationToken);
        if (created is not null)
        {
            return await ConfirmEnrollmentAsync(created, customer.Id, subscriptionReference, created: true, cancellationToken);
        }

        // Maxio enforces unique references on the site. Read back the winner of a concurrent write.
        var reconciled = await client.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (reconciled is null)
        {
            throw new SubscriptionBillingException(BillingFailure.EnrollmentRejected);
        }

        return await ConfirmEnrollmentAsync(reconciled, customer.Id, subscriptionReference, created: false, cancellationToken);
    }

    private async Task<SubscriptionEnrollment> ConfirmEnrollmentAsync(MaxioSubscription subscription, long customerId,
        string reference, bool created, CancellationToken ct)
    {
        var result = MapSubscription(subscription, customerId, reference);
        // A racing lookup can see the subscription before Maxio finishes creating the first invoice.
        // Allow a short read-only wait; if still pending, report Maxio's actual state rather than inventing a date.
        for (var delay = 150; delay <= 600 &&
            (result.State == "pending" || (result.State == "active" && result.NextBillingAt is null)); delay *= 2)
        {
            await Task.Delay(delay, ct);
            if (await client.FindSubscriptionAsync(reference, ct) is { } updated)
            {
                result = MapSubscription(updated, customerId, reference);
            }
        }

        return new SubscriptionEnrollment(result, created);
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        await ReadSiteAsync(cancellationToken);
        var customer = await FindCustomerAsync(Reference("customer", userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        var subscriptions = new List<ShopperSubscription>();
        await foreach (var item in client.ListSubscriptionsAsync(customer.Id, cancellationToken))
        {
            subscriptions.Add(MapSubscription(item?.Subscription, customer.Id));
        }

        return subscriptions;
    }

    private async Task<MaxioSite> ReadSiteAsync(CancellationToken ct)
    {
        var site = await client.ReadSiteAsync(ct);
        if (!environment.IsProduction() && !site.Test)
        {
            logger.LogError("Maxio billing outside Production requires a Maxio test site.");
            throw new SubscriptionBillingException(BillingFailure.Unavailable);
        }
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw client.InvalidResponse("ReadSite");
        }

        return site;
    }

    private async Task<MaxioProduct?> FindPlanAsync(string family, string handle, CancellationToken ct)
    {
        await foreach (var item in client.ListProductsAsync(family, ct))
        {
            if (AvailableProduct(item) is { } product && string.Equals(product.Handle, handle, StringComparison.Ordinal))
            {
                return product;
            }
        }

        return null;
    }

    private MaxioProduct? AvailableProduct(ProductEnvelope? item)
    {
        var product = item?.Product ?? throw client.InvalidResponse("ListProducts");
        if (product.ArchivedAt is not null || product.RequireCreditCard == true || string.IsNullOrWhiteSpace(product.Handle))
        {
            return null;
        }
        if (product.Id <= 0 || string.IsNullOrWhiteSpace(product.Name) || product.PriceInCents is null or < 0 ||
            product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw client.InvalidResponse("ListProducts");
        }

        return product;
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await client.FindCustomerAsync(reference, ct);
        return customer is null ? null : VerifyCustomer(customer, reference);
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(BillingShopper shopper, string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shopper.FirstName) || string.IsNullOrWhiteSpace(shopper.LastName))
        {
            throw new SubscriptionBillingException(BillingFailure.CustomerNameRequired);
        }

        var created = await client.CreateCustomerAsync(shopper, reference, ct);
        return created is not null ? VerifyCustomer(created, reference)
            : await FindCustomerAsync(reference, ct) ?? throw new SubscriptionBillingException(BillingFailure.EnrollmentRejected);
    }

    private MaxioCustomer VerifyCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase)
            ? customer : throw client.InvalidResponse("CustomerReference");

    private ShopperSubscription MapSubscription(MaxioSubscription? subscription, long customerId, string? reference = null)
    {
        if (subscription is null || subscription.Customer?.Id != customerId || subscription.Id <= 0 ||
            (reference is not null && !string.Equals(subscription.Reference, reference, StringComparison.Ordinal)) ||
            subscription.ProductPriceInCents is null or < 0 || string.IsNullOrWhiteSpace(subscription.Currency) ||
            string.IsNullOrWhiteSpace(subscription.State))
        {
            throw client.InvalidResponse("Subscription");
        }

        return new ShopperSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents.Value, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }

    private static string Reference(string kind, params string[] parts)
    {
        // Hash a structured tuple to keep references short, opaque and unambiguous across handles and hosts.
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts));
        return $"eshop-{kind}-{Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant()}";
    }
}
