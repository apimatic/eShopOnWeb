using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionService(MaxioClient maxio, IOptions<MaxioOptions> options)
{
    private readonly string? _familyHandle = options.Value.ProductFamilyHandle;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await maxio.ListProductsAsync(cancellationToken);
        var site = await maxio.GetSiteAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw new MaxioException();
        }

        return products.Where(CanSubscribe)
            .Select(product => new SubscriptionPlan(product.Handle!, product.Name, product.Description,
                product.PriceInCents ?? throw new MaxioException(), site.Currency,
                product.Interval ?? throw new MaxioException(), product.IntervalUnit ?? throw new MaxioException()))
            .ToArray();
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)?> SubscribeAsync(string userId,
        string email, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(userId);
        var referenceBytes = Encoding.UTF8.GetBytes($"{customerReference}:{planHandle}");
        var subscriptionReference = $"eshop-sub-{Convert.ToHexString(SHA256.HashData(referenceBytes))}";
        var existing = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            var current = await WaitForEnrollmentAsync(existing, subscriptionReference, cancellationToken);
            return (ToDetails(current, customerReference), false);
        }

        var product = await maxio.FindProductAsync(planHandle, cancellationToken);
        if (product is null || product.Handle != planHandle || !CanSubscribe(product))
        {
            return null;
        }

        var site = await maxio.GetSiteAsync(cancellationToken);
        // Cardless signup uses Maxio's invoice-based collection on either invoicing architecture.
        var collectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => "remittance",
            false => "invoice",
            null => throw new MaxioException()
        };

        var customer = await maxio.FindCustomerAsync(customerReference, cancellationToken)
            ?? await maxio.CreateCustomerAsync(new MaxioCreateCustomer("eShop", "Shopper", email, customerReference),
                cancellationToken);
        if (customer.Id <= 0 || customer.Reference != customerReference)
        {
            throw new MaxioException();
        }

        var result = await maxio.CreateSubscriptionAsync(new MaxioCreateSubscription(customer.Id, planHandle,
            subscriptionReference, collectionMethod), cancellationToken);
        var subscription = await WaitForEnrollmentAsync(result.Subscription, subscriptionReference, cancellationToken);
        return (ToDetails(subscription, customerReference), result.Created);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        if (customer.Id <= 0 || customer.Reference != reference)
        {
            throw new MaxioException();
        }

        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Where(item => item.Subscription.Product?.ProductFamily?.Handle == _familyHandle)
            .Select(item => ToDetails(item.Subscription, reference))
            .ToArray();
    }

    private bool CanSubscribe(MaxioProduct product) => product.ProductFamily?.Handle == _familyHandle &&
        product.ArchivedAt is null && product.RequireCreditCard is false && !string.IsNullOrWhiteSpace(product.Handle);

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    internal static bool IsEnrollmentPending(string state, DateTimeOffset? nextBillingDate) =>
        state == "pending" || (state == "active" && nextBillingDate is null);

    private async Task<MaxioSubscription> WaitForEnrollmentAsync(MaxioSubscription subscription, string reference,
        CancellationToken cancellationToken)
    {
        if (!IsEnrollmentPending(subscription.State, subscription.NextAssessmentAt))
        {
            return subscription;
        }

        // A concurrent lookup can see the subscription before Maxio has assigned the billing date.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (IsEnrollmentPending(subscription.State, subscription.NextAssessmentAt))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), wait.Token);
                subscription = await maxio.FindSubscriptionAsync(reference, wait.Token) ?? subscription;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // If Maxio is still processing, expose that state and let the shopper refresh their subscriptions.
        }

        return subscription;
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription, string customerReference)
    {
        if (subscription.Id <= 0 || subscription.Customer?.Reference != customerReference ||
            string.IsNullOrWhiteSpace(subscription.Product?.Handle) || string.IsNullOrWhiteSpace(subscription.Product.Name) ||
            string.IsNullOrWhiteSpace(subscription.Currency) || string.IsNullOrWhiteSpace(subscription.State) ||
            subscription.ProductPriceInCents is not { } priceInCents)
        {
            throw new MaxioException();
        }

        return new SubscriptionDetails(subscription.Id, subscription.Product.Handle, subscription.Product.Name,
            priceInCents, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }
}
