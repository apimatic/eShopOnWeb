using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionBilling(MaxioClient maxio)
{
    internal async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await maxio.GetSiteAsync(cancellationToken);
        var currency = site.Currency ?? throw MaxioException.InvalidResponse();
        var plans = new List<SubscriptionPlan>();

        await foreach (var product in maxio.ListProductsAsync(cancellationToken))
        {
            if (CanSubscribe(product))
            {
                plans.Add(new SubscriptionPlan(
                    product.Handle!, product.Name ?? throw MaxioException.InvalidResponse(), product.Description,
                    product.PriceInCents ?? throw MaxioException.InvalidResponse(), currency,
                    product.Interval ?? throw MaxioException.InvalidResponse(),
                    product.IntervalUnit ?? throw MaxioException.InvalidResponse()));
            }
        }

        return plans;
    }

    internal async Task<(ShopSubscription? Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string productHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user);
        var handleHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(productHandle)));
        var subscriptionReference = $"eshop-subscription-{user.Id}-{handleHash}";
        var subscription = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (subscription is not null)
        {
            return (ConfirmSubscription(subscription, subscriptionReference, customerReference), false);
        }

        await foreach (var product in maxio.ListProductsAsync(cancellationToken))
        {
            if (!CanSubscribe(product) || product.Handle != productHandle)
            {
                continue;
            }

            var site = await maxio.GetSiteAsync(cancellationToken);
            var customer = await GetOrCreateCustomerAsync(user, customerReference, cancellationToken);
            // Paid plans without a payment profile use Maxio's invoice collection mode.
            var collectionMethod = site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";

            try
            {
                subscription = await maxio.CreateSubscriptionAsync(subscriptionReference, customer.Id, productHandle,
                    collectionMethod, cancellationToken);
                return (ConfirmSubscription(subscription, subscriptionReference, customerReference), true);
            }
            catch (MaxioException ex) when (ex.StatusCode == StatusCodes.Status422UnprocessableEntity)
            {
                // Maxio enforces reference uniqueness. A concurrent request may have enrolled this shopper.
                subscription = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
                if (subscription is null)
                {
                    throw;
                }

                return (ConfirmSubscription(subscription, subscriptionReference, customerReference), false);
            }
        }

        return (null, false);
    }

    internal async Task<IReadOnlyList<ShopSubscription>> ListSubscriptionsAsync(ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user);
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<ShopSubscription>();
        }

        var subscriptions = await maxio.ListSubscriptionsAsync(ConfirmCustomer(customer, reference).Id, cancellationToken);
        return subscriptions.Select(item => ToSubscription(item?.Subscription ?? throw MaxioException.InvalidResponse()))
            .ToArray();
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, string reference,
        CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "An account email is required to subscribe.");
            }

            // The storefront Identity profile has an email address and no separate name fields.
            var accountName = user.Email.Split('@', 2)[0];
            try
            {
                customer = await maxio.CreateCustomerAsync(reference, accountName, user.Email, cancellationToken);
            }
            catch (MaxioException ex) when (ex.StatusCode == StatusCodes.Status422UnprocessableEntity)
            {
                customer = await maxio.FindCustomerAsync(reference, cancellationToken);
                if (customer is null)
                {
                    throw;
                }
            }
        }

        return ConfirmCustomer(customer, reference);
    }

    private static bool CanSubscribe(MaxioProduct product) =>
        product.ArchivedAt is null && product.RequireCreditCard == false && !string.IsNullOrEmpty(product.Handle);

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";

    private static MaxioCustomer ConfirmCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw MaxioException.InvalidResponse();

    private static ShopSubscription ConfirmSubscription(MaxioSubscription subscription, string reference,
        string customerReference)
    {
        if (subscription.Reference != reference || subscription.Customer?.Reference != customerReference)
        {
            throw MaxioException.InvalidResponse();
        }

        return ToSubscription(subscription);
    }

    private static ShopSubscription ToSubscription(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) ||
            string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw MaxioException.InvalidResponse();
        }

        return new ShopSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }
}
