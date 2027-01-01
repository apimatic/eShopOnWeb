using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class SubscriptionBillingService(MaxioClient maxio)
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await maxio.ListProductsAsync(cancellationToken);
        var site = await maxio.ReadSiteAsync(cancellationToken);
        return products.Where(product => product.CanSubscribe)
            .Select(product => new SubscriptionPlan(product.Handle!, product.Name, product.Description,
                product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit))
            .ToArray();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        var subscriptions = (await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken))
            .Where(subscription => subscription.Product is not null)
            .ToArray();
        var siteCurrency = subscriptions.Any(subscription => string.IsNullOrEmpty(subscription.Currency))
            ? (await maxio.ReadSiteAsync(cancellationToken)).Currency : null;
        return subscriptions.Select(subscription => ToShopperSubscription(subscription, customer.Id, siteCurrency)).ToArray();
    }

    public async Task<SubscriptionEnrollment?> SubscribeAsync(string userId, string email, string planHandle,
        CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(userId);
        var reference = "eshop-subscription-" + Digest($"{customerReference}:{planHandle}");
        var existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
        if (existing is not null)
        {
            if (existing.Customer.Reference != customerReference)
            {
                throw new MaxioApiException("Maxio returned a subscription for a different customer.");
            }

            return await ConfirmEnrollmentAsync(existing, existing.Customer.Id, created: false, siteCurrency: null, cancellationToken);
        }

        var products = await maxio.ListProductsAsync(cancellationToken);
        if (!products.Any(product => product.CanSubscribe && product.Handle == planHandle))
        {
            return null;
        }

        var site = await maxio.ReadSiteAsync(cancellationToken);
        var customer = await EnsureCustomerAsync(customerReference, email, cancellationToken);
        // Cardless signups are invoiced using the site's invoicing architecture.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        // The lookup handles replays after Maxio's uniqueness-token window has elapsed.
        var uniquenessToken = Digest($"{customer.Id}:{reference}");
        MaxioSubscription created;
        try
        {
            created = await maxio.CreateSubscriptionAsync(customer.Id, planHandle, reference, uniquenessToken,
                collectionMethod, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            // A concurrent request may still be completing when Maxio rejects this one.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var recovered = await maxio.FindSubscriptionAsync(reference, cancellationToken);
                if (recovered is not null)
                {
                    return await ConfirmEnrollmentAsync(recovered, customer.Id, created: false, site.Currency, cancellationToken);
                }

                if (attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), cancellationToken);
                }
            }

            throw new MaxioApiException("The subscription could not yet be confirmed.", HttpStatusCode.ServiceUnavailable, "1");
        }

        return await ConfirmEnrollmentAsync(created, customer.Id, created: true, site.Currency, cancellationToken);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var existing = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await maxio.CreateCustomerAsync(reference, email, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces uniqueness on the reference, including when two requests race.
            existing = await maxio.FindCustomerAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    private async Task<SubscriptionEnrollment> ConfirmEnrollmentAsync(MaxioSubscription subscription, long customerId,
        bool created, string? siteCurrency, CancellationToken cancellationToken)
    {
        // Maxio can return pending while it finishes signup and sets the first renewal date.
        for (var attempt = 0; subscription.State == "pending" && attempt < 4; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200 * (1 << attempt)), cancellationToken);
            subscription = await maxio.ReadSubscriptionAsync(subscription.Id, cancellationToken) ?? subscription;
        }

        if (string.IsNullOrEmpty(subscription.Currency) && siteCurrency is null)
        {
            siteCurrency = (await maxio.ReadSiteAsync(cancellationToken)).Currency;
        }

        return new SubscriptionEnrollment(ToShopperSubscription(subscription, customerId, siteCurrency), created);
    }

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static ShopperSubscription ToShopperSubscription(MaxioSubscription subscription, long customerId, string? siteCurrency)
    {
        if (subscription.Customer.Id != customerId || subscription.Product is not { } plan)
        {
            throw new MaxioApiException("Maxio returned an unexpected subscription.");
        }

        return new ShopperSubscription(subscription.Id, plan.Handle, plan.Name, subscription.ProductPriceInCents,
            string.IsNullOrEmpty(subscription.Currency) ? siteCurrency! : subscription.Currency,
            plan.Interval, plan.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }
}
