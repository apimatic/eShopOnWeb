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

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;

    internal SubscriptionService(MaxioClient maxio) => _maxio = maxio;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(cancellationToken);
        var available = products.Where(IsAvailable).ToArray();
        if (available.Length == 0)
        {
            return Array.Empty<SubscriptionPlan>();
        }

        var currency = await _maxio.ReadCurrencyAsync(cancellationToken);
        return available.Select(product => ToPlan(product, currency)).ToArray();
    }

    public async Task<(ShopperSubscription Subscription, bool Created)?> SubscribeAsync(
        string userId, string email, string handle, CancellationToken cancellationToken)
    {
        var customerReference = $"eshoponweb-{ReferenceKey(userId)}";
        var subscriptionReference = $"{customerReference}-{ReferenceKey(handle)}";
        var customer = await FindCustomerAsync(customerReference, cancellationToken);
        if (customer is not null)
        {
            var existing = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                return (ToSubscription(existing, customer.Id, subscriptionReference), false);
            }
        }

        var product = await _maxio.FindProductAsync(handle, cancellationToken);
        if (product is null || product.Handle != handle || !IsAvailable(product))
        {
            return null;
        }

        customer ??= await CreateCustomerAsync(customerReference, email, cancellationToken);

        try
        {
            var subscription = await _maxio.CreateSubscriptionAsync(customer.Id, handle, subscriptionReference, cancellationToken);
            return (ToSubscription(subscription, customer.Id, subscriptionReference), true);
        }
        catch (MaxioException exception) when (exception.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio rejects duplicate references even when another API instance wins the race.
            var existing = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                return (ToSubscription(existing, customer.Id, subscriptionReference), false);
            }

            throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "Maxio could not enroll this account in the selected plan.");
        }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync($"eshoponweb-{ReferenceKey(userId)}", cancellationToken);
        if (customer is null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(subscription => ToSubscription(subscription, customer.Id)).ToArray();
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
        return customer is null ? null : VerifyCustomer(customer, reference);
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        try
        {
            var customer = await _maxio.CreateCustomerAsync(reference, email, cancellationToken);
            return VerifyCustomer(customer, reference);
        }
        catch (MaxioException exception) when (exception.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            var existing = await FindCustomerAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    private bool IsAvailable(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null && product.RequireCreditCard == false
        && product.ProductFamily?.Handle == _maxio.ProductFamilyHandle;

    private static SubscriptionPlan ToPlan(MaxioProduct product, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Name) || product.PriceInCents is null || product.Interval is null
            || string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw MaxioException.InvalidResponse();
        }

        return new SubscriptionPlan(product.Handle!, product.Name, product.Description, product.PriceInCents.Value,
            currency, product.Interval.Value, product.IntervalUnit);
    }

    private static MaxioCustomer VerifyCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw MaxioException.InvalidResponse();

    private static ShopperSubscription ToSubscription(MaxioSubscription subscription, long customerId, string? reference = null)
    {
        if (subscription.Id <= 0 || subscription.Customer?.Id != customerId || string.IsNullOrWhiteSpace(subscription.State)
            || (reference is not null && subscription.Reference != reference))
        {
            throw MaxioException.InvalidResponse();
        }

        return new ShopperSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, subscription.CurrentPeriodEndsAt);
    }

    private static string ReferenceKey(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
