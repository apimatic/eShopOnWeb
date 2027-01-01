using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class SubscriptionBilling(MaxioClient maxio)
{
    public const string ShopperPolicy = "SubscriptionShopper";

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await maxio.ListProductsAsync(cancellationToken);
        var currency = await maxio.GetSiteCurrencyAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw BillingException.InvalidResponse();
        }

        return products.Where(CanSubscribe)
            .Select(plan => new SubscriptionPlan(plan.Handle!, plan.Name, plan.Description,
                plan.PriceInCents, currency, plan.Interval, plan.IntervalUnit))
            .ToArray();
    }

    public async Task<(SubscriptionDetails Details, bool Created)> SubscribeAsync(ApplicationUser user, string handle,
        CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var subscriptionReference = Reference("eshop-subscription", customerReference, maxio.ProductFamilyHandle, handle);
        var existing = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return (ConfirmSubscription(existing, customerReference, subscriptionReference), false);
        }

        var plan = await maxio.FindProductAsync(handle, cancellationToken);
        if (plan is null || plan.Handle != handle || !CanSubscribe(plan))
        {
            throw new BillingException(StatusCodes.Status404NotFound, "This subscription plan is unavailable.");
        }

        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        try
        {
            var subscription = await maxio.CreateSubscriptionAsync(customer.Id, handle, subscriptionReference, cancellationToken);
            return (ConfirmSubscription(subscription, customerReference, subscriptionReference), true);
        }
        catch (BillingException exception) when (exception.ProviderStatus == HttpStatusCode.Conflict)
        {
            // A concurrent write may still be completing. Reconcile by reference without posting again.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), cancellationToken);
                existing = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
                if (existing is not null)
                {
                    return (ConfirmSubscription(existing, customerReference, subscriptionReference), false);
                }
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        ValidateCustomer(customer, reference);
        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(subscription =>
        {
            ValidateCustomer(subscription.Customer, reference);
            return Summarize(subscription);
        }).ToArray();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Your account needs an email address to subscribe.");
            }

            try
            {
                customer = await maxio.CreateCustomerAsync(reference, user.Email, cancellationToken);
            }
            catch (BillingException exception) when (exception.ProviderStatus is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
            {
                // Maxio enforces unique customer references even when requests race across API instances.
                customer = await maxio.FindCustomerAsync(reference, cancellationToken);
                if (customer is null)
                {
                    throw;
                }
            }
        }

        ValidateCustomer(customer, reference);
        return customer;
    }

    private bool CanSubscribe(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null &&
        !product.RequireCreditCard && product.ProductFamily?.Handle == maxio.ProductFamilyHandle;

    private static string CustomerReference(string userId) => Reference("eshop-customer", userId);

    private static string Reference(string prefix, params string[] parts) =>
        $"{prefix}-{Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)))}";

    private static void ValidateCustomer(MaxioCustomer? customer, string reference)
    {
        if (customer is null || customer.Id <= 0 || customer.Reference != reference)
        {
            throw BillingException.InvalidResponse();
        }
    }

    private static SubscriptionDetails ConfirmSubscription(MaxioSubscription subscription, string customerReference, string subscriptionReference)
    {
        ValidateCustomer(subscription.Customer, customerReference);
        if (subscription.Reference != subscriptionReference || subscription.Product is null)
        {
            throw BillingException.InvalidResponse();
        }

        return Summarize(subscription);
    }

    private static SubscriptionDetails Summarize(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw BillingException.InvalidResponse();
        }

        return new SubscriptionDetails(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval, subscription.Product?.IntervalUnit,
            subscription.State, subscription.CurrentPeriodEndsAt);
    }
}
