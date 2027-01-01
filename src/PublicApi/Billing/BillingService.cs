using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingService
{
    public const string PolicyName = "SubscriptionBilling";

    private static readonly int[] ConfirmationDelays = { 0, 200, 500, 1000, 1500 };
    private readonly MaxioClient _client;

    public BillingService(MaxioClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(cancellationToken);
        var available = products.Where(IsAvailable).ToArray();
        if (available.Length == 0)
        {
            return Array.Empty<SubscriptionPlan>();
        }

        var site = await _client.GetSiteAsync(cancellationToken);
        return available.Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.PriceInCents, site.Currency, p.Interval, p.IntervalUnit))
            .ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await _client.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(OwnedCustomerId(customer, reference), cancellationToken);
        return subscriptions.Select(item => ToDetails(item.Subscription)).ToArray();
    }

    public async Task<(SubscriptionDetails Details, bool Created)?> SubscribeAsync(string userId, string email,
        string productHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(userId);
        var subscriptionReference = "eshop-subscription-" + HashReference($"{customerReference}:{productHandle}");
        var existing = await _client.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            var confirmed = await ConfirmSubscriptionAsync(existing, customerReference, subscriptionReference, cancellationToken);
            return (confirmed, false);
        }

        var products = await _client.ListProductsAsync(cancellationToken);
        if (!products.Any(p => IsAvailable(p) && string.Equals(p.Handle, productHandle, StringComparison.Ordinal)))
        {
            return null;
        }

        var site = await _client.GetSiteAsync(cancellationToken);
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var customerId = await EnsureCustomerAsync(customerReference, email, cancellationToken);
        MaxioSubscription? created;
        try
        {
            created = await _client.CreateSubscriptionAsync(customerId, productHandle, subscriptionReference,
                paymentCollectionMethod, cancellationToken);
        }
        catch (MaxioException ex) when (ex.UpstreamStatusCode == HttpStatusCode.Conflict)
        {
            created = null;
        }
        catch (MaxioException ex) when (ex.UpstreamStatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw EnrollmentDeclined(ex.UpstreamStatusCode);
        }

        var details = await ConfirmSubscriptionAsync(created, customerReference, subscriptionReference, cancellationToken);
        return (details, created is not null);
    }

    private async Task<long> EnsureCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return OwnedCustomerId(customer, reference);
        }

        try
        {
            customer = await _client.CreateCustomerAsync(reference, email, cancellationToken);
        }
        catch (MaxioException ex) when (ex.UpstreamStatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A concurrent signup may have created the unique customer reference first.
            customer = await _client.FindCustomerAsync(reference, cancellationToken);
            if (customer is null)
            {
                throw;
            }
        }

        return OwnedCustomerId(customer, reference);
    }

    private static bool IsAvailable(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null
        && product.ProductFamily?.ArchivedAt is null && !product.RequireCreditCard;

    private static long OwnedCustomerId(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && string.Equals(customer.Reference, reference, StringComparison.Ordinal)
            ? customer.Id : throw new MaxioException("Billing service returned an unexpected customer.");

    private async Task<SubscriptionDetails> ConfirmSubscriptionAsync(MaxioSubscription? subscription, string customerReference,
        string subscriptionReference, CancellationToken cancellationToken)
    {
        // Maxio can expose a pending record while the original signup is still completing.
        foreach (var delay in ConfirmationDelays)
        {
            if (delay != 0 || subscription is null)
            {
                await Task.Delay(delay, cancellationToken);
                subscription = await _client.FindSubscriptionAsync(subscriptionReference, cancellationToken);
            }

            if (subscription is null)
            {
                continue;
            }

            if (subscription.Id <= 0 || !string.Equals(subscription.Customer?.Reference, customerReference, StringComparison.Ordinal)
                || !string.Equals(subscription.Reference, subscriptionReference, StringComparison.Ordinal))
            {
                throw new MaxioException("Billing service returned an unexpected subscription.");
            }

            if (subscription.State == "failed_to_create")
            {
                throw EnrollmentDeclined();
            }

            if (subscription.State != "pending")
            {
                return ToDetails(subscription);
            }
        }

        throw new MaxioException("Billing service has not confirmed enrollment yet. Try again shortly.",
            StatusCodes.Status503ServiceUnavailable, retryAfter: "2");
    }

    private static MaxioException EnrollmentDeclined(HttpStatusCode? upstreamStatus = null) =>
        new("Billing service declined enrollment for this plan.", StatusCodes.Status422UnprocessableEntity, upstreamStatus);

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription) =>
        new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
            subscription.Currency, subscription.State, subscription.NextAssessmentAt);

    private static string CustomerReference(string userId) => "eshop-customer-" + HashReference(userId);

    private static string HashReference(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
