using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingSubscriptions
{
    private static readonly TimeSpan[] LookupDelays =
    {
        TimeSpan.Zero, TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(450), TimeSpan.FromSeconds(1)
    };

    private readonly MaxioClient _client;

    public BillingSubscriptions(MaxioClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await _client.GetSiteAsync(cancellationToken);
        var currency = site.Currency ?? throw MaxioException.InvalidResponse("read site currency");
        var plans = new List<SubscriptionPlan>();
        await foreach (var product in _client.ListProductsAsync(cancellationToken))
        {
            if (IsAvailable(product))
            {
                plans.Add(ToPlan(product, currency));
            }
        }

        return plans;
    }

    public async Task<(ShopperSubscription Subscription, bool Created)?> SubscribeAsync(
        string userId, string email, string planHandle, CancellationToken cancellationToken)
    {
        // Maxio enforces reference uniqueness for both resources, including concurrent requests.
        var customerReference = GetCustomerReference(userId);
        var subscriptionKey = $"{customerReference}:{planHandle}";
        var subscriptionReference = $"eshop-subscription-{Hash(subscriptionKey)}";
        var existing = await _client.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing != null)
        {
            return (ConfirmEnrollment(existing, customerReference, subscriptionReference), false);
        }

        if (!await PlanIsAvailableAsync(planHandle, cancellationToken))
        {
            return null;
        }

        var site = await _client.GetSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
        var customer = await _client.FindCustomerAsync(customerReference, cancellationToken);
        if (customer == null)
        {
            (customer, _) = await CreateOrFindAsync(
                () => _client.CreateCustomerAsync(customerReference, email, cancellationToken),
                () => _client.FindCustomerAsync(customerReference, cancellationToken), cancellationToken);
        }

        ConfirmCustomer(customer, customerReference);
        var (subscription, created) = await CreateOrFindAsync(
            () => _client.CreateSubscriptionAsync(customer.Id, planHandle, subscriptionReference, collectionMethod, cancellationToken),
            () => _client.FindSubscriptionAsync(subscriptionReference, cancellationToken), cancellationToken);
        return (ConfirmEnrollment(subscription, customerReference, subscriptionReference), created);
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = GetCustomerReference(userId);
        var customer = await _client.FindCustomerAsync(reference, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        ConfirmCustomer(customer, reference);
        var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return Array.ConvertAll(subscriptions, subscription =>
        {
            if (subscription.Customer?.Id != customer.Id)
            {
                throw MaxioException.InvalidResponse("confirm subscription owner");
            }

            return ToSubscription(subscription);
        });
    }

    private async Task<bool> PlanIsAvailableAsync(string planHandle, CancellationToken cancellationToken)
    {
        await foreach (var product in _client.ListProductsAsync(cancellationToken))
        {
            if (IsAvailable(product) && string.Equals(product.Handle, planHandle, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAvailable(MaxioProduct product) =>
        product.ArchivedAt == null && product.RequireCreditCard == false && !string.IsNullOrWhiteSpace(product.Handle);

    private static SubscriptionPlan ToPlan(MaxioProduct product, string currency)
    {
        if (product.Name == null || product.PriceInCents is not long price ||
            product.Interval is not int interval || product.IntervalUnit == null)
        {
            throw MaxioException.InvalidResponse("read plan pricing");
        }

        return new SubscriptionPlan(product.Handle!, product.Name, price, currency, interval, product.IntervalUnit);
    }

    private static ShopperSubscription ConfirmEnrollment(MaxioSubscription subscription, string customerReference, string reference)
    {
        if (subscription.Reference != reference || subscription.Customer?.Reference != customerReference)
        {
            throw MaxioException.InvalidResponse("confirm enrollment owner");
        }

        return ToSubscription(subscription);
    }

    private static ShopperSubscription ToSubscription(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || subscription.State == null)
        {
            throw MaxioException.InvalidResponse("read subscription");
        }

        return new ShopperSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }

    private static void ConfirmCustomer(MaxioCustomer customer, string reference)
    {
        if (customer.Id <= 0 || customer.Reference != reference)
        {
            throw MaxioException.InvalidResponse("confirm customer identity");
        }
    }

    private static string GetCustomerReference(string userId) => $"eshop-user-{Hash(userId)}";

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static async Task<(T Value, bool Created)> CreateOrFindAsync<T>(
        Func<Task<T>> create, Func<Task<T?>> lookup, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return (await create(), true);
        }
        catch (MaxioException ex) when (ex.ProviderStatus == HttpStatusCode.UnprocessableEntity)
        {
            // The winning request can still be in progress when Maxio rejects the duplicate.
            foreach (var delay in LookupDelays)
            {
                await Task.Delay(delay, cancellationToken);
                var existing = await lookup();
                if (existing != null)
                {
                    return (existing, false);
                }
            }

            throw;
        }
    }
}
