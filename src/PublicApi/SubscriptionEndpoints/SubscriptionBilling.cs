using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBilling(MaxioClient maxio)
{
    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        await foreach (var product in maxio.ListProductsAsync(cancellationToken))
        {
            if (IsAvailable(product))
            {
                products.Add(product);
            }
        }

        if (products.Count == 0)
        {
            return [];
        }

        var currency = await maxio.GetCurrencyAsync(cancellationToken);
        return products.Select(product => new SubscriptionPlan(
            product.Handle, product.Name, product.Description,
            product.PriceInCents ?? throw MaxioException.InvalidResponse(),
            currency,
            product.Interval ?? throw MaxioException.InvalidResponse(),
            product.IntervalUnit ?? throw MaxioException.InvalidResponse())).ToArray();
    }

    public async Task<(ShopperSubscription Subscription, bool Created)?> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        // Maxio enforces unique references on the site, including across API instances.
        var customerReference = CustomerReference(user.Id);
        var subscriptionReference = "eshop-subscription-" + ReferenceHash($"{customerReference}:{planHandle}");
        var subscription = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (subscription is not null)
        {
            subscription = await ConfirmSubscriptionAsync(subscriptionReference, subscription, cancellationToken);
            return (ToShopperSubscription(subscription, customerReference), false);
        }

        var plan = await FindPlanAsync(planHandle, cancellationToken);
        if (plan is null)
        {
            return null;
        }

        var customer = await GetOrCreateCustomerAsync(user, customerReference, cancellationToken);
        subscription = await maxio.CreateSubscriptionAsync(customer.Id, plan.Handle, subscriptionReference, cancellationToken);
        var confirmed = await ConfirmSubscriptionAsync(subscriptionReference, subscription, cancellationToken);
        return (ToShopperSubscription(confirmed, customerReference), subscription is not null);
    }

    private async Task<MaxioSubscription> ConfirmSubscriptionAsync(
        string reference, MaxioSubscription? subscription, CancellationToken cancellationToken)
    {
        var referenceExists = subscription is not null;
        if (subscription is null or { State: "pending" })
        {
            // The reference can be reserved before Maxio finishes the initial assessment.
            subscription = await WaitForReferenceAsync(async token =>
            {
                var match = await maxio.FindSubscriptionAsync(reference, token);
                referenceExists |= match is not null;
                return match is { State: not "pending" } ? match : null;
            }, cancellationToken);
        }

        if (subscription is null && referenceExists)
        {
            throw MaxioException.Unavailable();
        }
        if (subscription is null or { State: "failed_to_create" })
        {
            throw new MaxioException(StatusCodes.Status422UnprocessableEntity,
                "The billing provider could not confirm enrollment. You can safely retry.");
        }
        if (subscription.Reference != reference)
        {
            throw MaxioException.InvalidResponse();
        }

        return subscription;
    }

    public async Task<IReadOnlyList<ShopperSubscription>> GetMySubscriptionsAsync(
        string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return [];
        }

        var subscriptions = await maxio.ListCustomerSubscriptionsAsync(VerifyCustomer(customer, reference).Id, cancellationToken);
        return subscriptions.Select(item => ToShopperSubscription(item?.Subscription, reference)).ToArray();
    }

    private async Task<MaxioProduct?> FindPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        await foreach (var product in maxio.ListProductsAsync(cancellationToken))
        {
            if (string.Equals(product.Handle, planHandle, StringComparison.Ordinal) && IsAvailable(product))
            {
                return product;
            }
        }

        return null;
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(
        ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new MaxioException(StatusCodes.Status422UnprocessableEntity,
                    "Add an email address to your account before subscribing.");
            }

            customer = await maxio.CreateCustomerAsync(reference, user.Email, cancellationToken)
                ?? await WaitForReferenceAsync(token => maxio.FindCustomerAsync(reference, token), cancellationToken);
        }

        return VerifyCustomer(customer, reference);
    }

    private static bool IsAvailable(MaxioProduct product) =>
        product.ArchivedAt is null && product.RequireCreditCard is false && !string.IsNullOrWhiteSpace(product.Handle);

    private static string CustomerReference(string userId) => "eshop-customer-" + ReferenceHash(userId);

    private static string ReferenceHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static MaxioCustomer VerifyCustomer(MaxioCustomer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw MaxioException.InvalidResponse();

    private static ShopperSubscription ToShopperSubscription(MaxioSubscription? subscription, string customerReference)
    {
        if (subscription is not { Id: > 0 } || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw MaxioException.InvalidResponse();
        }

        VerifyCustomer(subscription.Customer, customerReference);
        return new ShopperSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }

    private static async Task<T?> WaitForReferenceAsync<T>(
        Func<CancellationToken, Task<T?>> lookup, CancellationToken cancellationToken) where T : class
    {
        foreach (var delay in new[] { 0, 150, 300, 600, 1200 })
        {
            await Task.Delay(delay, cancellationToken);
            var match = await lookup(cancellationToken);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }
}
