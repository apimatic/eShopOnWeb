using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionService : ISubscriptionService
{
    private readonly MaxioBillingClient _maxio;

    public SubscriptionService(MaxioBillingClient maxio)
    {
        _maxio = maxio;
    }

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(cancellationToken);

        return catalog.Products
            .Where(IsAvailable)
            .Select(product => ToPlanResponse(product, catalog.Currency))
            .ToArray();
    }

    public async Task<SubscriptionResponse> SubscribeAsync(
        ApplicationUser user,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Id))
        {
            throw new InvalidOperationException("The authenticated eShop user has no identity ID.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new InvalidOperationException("The authenticated eShop user needs an email address to subscribe.");
        }

        var catalog = await GetCatalogAsync(cancellationToken);
        var plan = catalog.Products.FirstOrDefault(product =>
            IsAvailable(product) && string.Equals(product.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan == null || string.IsNullOrWhiteSpace(plan.Handle))
        {
            throw new SubscriptionPlanNotFoundException();
        }

        var customer = await EnsureCustomerAsync(user, cancellationToken);
        var subscriptionReference = CreateStableReference("subscription", user.Id, plan.Handle);
        var existingSubscription = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existingSubscription != null)
        {
            return ToSubscriptionResponse(existingSubscription, catalog.Currency, plan);
        }

        var uniquenessToken = CreateStableToken("subscription", user.Id, plan.Handle);
        try
        {
            var created = await _maxio.CreateSubscriptionAsync(
                plan.Handle,
                customer.Reference ?? user.Id,
                subscriptionReference,
                uniquenessToken,
                cancellationToken);

            return ToSubscriptionResponse(created.Subscription, catalog.Currency, plan);
        }
        catch (MaxioApiException exception) when (IsDuplicateResponse(exception.StatusCode))
        {
            // Maxio rejects repeated uniqueness tokens. Read the committed subscription to return the same result.
            var committed = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (committed != null)
            {
                return ToSubscriptionResponse(committed, catalog.Currency, plan);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionResponse>> GetMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Id))
        {
            throw new InvalidOperationException("The authenticated eShop user has no identity ID.");
        }

        var customer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<SubscriptionResponse>();
        }

        var subscriptionsTask = _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var currencyTask = _maxio.GetSiteCurrencyAsync(cancellationToken);
        await Task.WhenAll(subscriptionsTask, currencyTask);

        var subscriptions = await subscriptionsTask;
        var currency = await currencyTask;

        return subscriptions
            .Select(subscription => ToSubscriptionResponse(subscription, currency, fallbackProduct: null))
            .ToArray();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer != null)
        {
            return customer;
        }

        var emailName = user.Email!.Split('@', 2)[0];
        var firstName = string.IsNullOrWhiteSpace(emailName) ? "eShopOnWeb" : emailName;

        try
        {
            return (await _maxio.CreateCustomerAsync(
                firstName,
                "Shopper",
                user.Email,
                user.Id,
                CreateStableToken("customer", user.Id),
                cancellationToken)).Customer;
        }
        catch (MaxioApiException exception) when (IsDuplicateResponse(exception.StatusCode))
        {
            // Customer references are unique in Maxio. Resolve a concurrent create or a timed-out retry by reference.
            var committed = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
            if (committed != null)
            {
                return committed;
            }

            throw;
        }
    }

    private async Task<CatalogSnapshot> GetCatalogAsync(CancellationToken cancellationToken)
    {
        var productsTask = _maxio.ListProductsAsync(cancellationToken);
        var currencyTask = _maxio.GetSiteCurrencyAsync(cancellationToken);
        await Task.WhenAll(productsTask, currencyTask);
        return new CatalogSnapshot(await productsTask, await currencyTask);
    }

    private static bool IsAvailable(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) &&
        product.ArchivedAt == null &&
        !product.RequireCreditCard;

    private static SubscriptionPlanResponse ToPlanResponse(MaxioProduct product, string currency)
    {
        return new SubscriptionPlanResponse
        {
            Handle = product.Handle!,
            Name = product.Name ?? product.Handle!,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents.HasValue ? product.PriceInCents.Value / 100m : null,
            Currency = currency,
            BillingInterval = product.Interval,
            BillingIntervalUnit = product.IntervalUnit
        };
    }

    private static SubscriptionResponse ToSubscriptionResponse(
        MaxioSubscription subscription,
        string currency,
        MaxioProduct? fallbackProduct)
    {
        var product = subscription.Product ?? fallbackProduct;
        var amount = subscription.ProductPriceInCents ?? product?.PriceInCents;

        return new SubscriptionResponse
        {
            Id = subscription.Id,
            PlanHandle = product?.Handle ?? fallbackProduct?.Handle,
            PlanName = product?.Name ?? fallbackProduct?.Name,
            PriceInCents = amount,
            Price = amount.HasValue ? amount.Value / 100m : null,
            Currency = currency,
            State = subscription.State,
            NextBillingDate = subscription.NextAssessmentAt,
            BillingInterval = product?.Interval,
            BillingIntervalUnit = product?.IntervalUnit
        };
    }

    private static bool IsDuplicateResponse(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.Conflict || statusCode == HttpStatusCode.UnprocessableEntity;

    private static string CreateStableReference(string resource, string userId, string planHandle) =>
        $"eshop-{CreateStableToken(resource, userId, planHandle)}";

    private static string CreateStableToken(string resource, string userId, string? planHandle = null)
    {
        var source = planHandle == null
            ? $"eshop/{resource}/{userId}"
            : $"eshop/{resource}/{userId}/{planHandle}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
    }

    private sealed class CatalogSnapshot
    {
        public CatalogSnapshot(IReadOnlyList<MaxioProduct> products, string currency)
        {
            Products = products;
            Currency = currency;
        }

        public IReadOnlyList<MaxioProduct> Products { get; }
        public string Currency { get; }
    }
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException()
        : base("The requested plan is not available.")
    {
    }
}
