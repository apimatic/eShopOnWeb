using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings,
    ILogger<MaxioGateway> logger)
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public async Task<Site> ReadSiteAsync(bool sandboxOnly, CancellationToken ct)
    {
        var site = (await ReadAsync(() => client.Sites.ReadSite(cancellationToken: ct)))?.Site;
        if (site == null || !string.Equals(site.Subdomain, settings.Subdomain, StringComparison.OrdinalIgnoreCase)
            || (sandboxOnly && site.Test != true) || site.Currency is not { Length: 3 })
            throw InvalidResponse();
        return site;
    }

    public async Task<SubscriptionPlans> GetOfferedPlansAsync(Site site, CancellationToken ct)
    {
        var plans = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        const int pageSize = 100;
        for (int page = 1; page <= 10; page++)
        {
            var batch = await ReadAsync(() => client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + settings.ProductFamilyHandle, Page = page,
                    PerPage = pageSize, IncludeArchived = false
                }, cancellationToken: ct));
            if (batch == null) throw InvalidResponse();
            foreach (var item in batch)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ArchivedAt != null || product.RequireCreditCard == true || product.Taxable == true
                    || product.TrialInterval > 0 || product.InitialChargeInCents > 0 || product.ExpirationInterval > 0)
                    continue;
                if ((product.ProductFamily?.Handle is string family && family != settings.ProductFamilyHandle)
                    || string.IsNullOrWhiteSpace(product.Handle) || product.Handle.Length > 255
                    || string.IsNullOrWhiteSpace(product.Name) || product.PriceInCents is not >= 0
                    || product.Interval is not > 0 || product.IntervalUnit is not { } unit || !unit.IsKnownValue())
                    throw InvalidResponse();
                if (!plans.TryAdd(product.Handle, new SubscriptionPlan(product.Handle, product.Name,
                    product.Description, product.PriceInCents.Value, site.Currency!, product.Interval.Value, unit.Value)))
                {
                    logger.LogWarning("Maxio repeated an offered plan while paging; catalog is incomplete.");
                    return new(plans.Values.ToArray(), true);
                }
            }
            if (batch.Count < pageSize) return new(plans.Values.ToArray(), false);
        }
        logger.LogWarning("Maxio plan catalog exceeded the page limit.");
        return new(plans.Values.ToArray(), true);
    }

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await ReadAsync(() => client.Customers.ReadCustomerByReference(
            new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
            cancellationToken: ct), allowMissing: true);
        return result == null ? null : VerifyCustomer(result.Customer, reference);
    }

    public async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(
            new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { Reference = reference, FirstName = "eShop", LastName = "Shopper", Email = email }
                }
            }, NoRetry, cancellationToken: ct);
        return VerifyCustomer(response?.Customer, reference);
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var result = await ReadAsync(() => client.Subscriptions.FindSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
            cancellationToken: ct), allowMissing: true);
        if (result == null) return null;
        return result.Subscription ?? throw InvalidResponse();
    }

    public async Task<Subscription> CreateSubscriptionAsync(string reference, int customerId, string handle, CollectionMethod method, CancellationToken ct)
    {
        var result = await client.Subscriptions.CreateSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription { Reference = reference, CustomerId = customerId, ProductHandle = handle, PaymentCollectionMethod = method }
                }
            }, NoRetry, cancellationToken: ct);
        return result?.Subscription ?? throw InvalidResponse();
    }

    public async Task<IReadOnlyList<SubscriptionResponse>> ListSubscriptionsAsync(int customerId, CancellationToken ct) =>
        await ReadAsync(() => client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct)) ?? throw InvalidResponse();

    public async Task<SubscriptionDetails> ConfirmAsync(Subscription subscription, string reference,
        string customerReference, int customerId, string handle, CancellationToken ct)
    {
        VerifySubscription(subscription, customerReference, customerId, reference, handle);
        if (subscription.State == null || subscription.ProductPriceInCents == null || subscription.Currency == null
            || subscription.Product?.Name == null
            || (subscription.State == SubscriptionState.Active && subscription.CurrentPeriodEndsAt == null))
        {
            var response = await ReadAsync(() => client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscription.Id!.Value },
                cancellationToken: ct));
            var details = response?.Subscription ?? throw InvalidResponse();
            VerifySubscription(details, customerReference, customerId, reference, handle);
            if (details.Id != subscription.Id) throw InvalidResponse();
            subscription = details;
        }
        return MapSubscription(subscription);
    }

    public static void VerifySubscription(Subscription subscription, string customerReference, int customerId,
        string? reference = null, string? handle = null)
    {
        if (subscription.Id is not > 0 || subscription.Customer?.Id != customerId ||
            (subscription.Customer.Reference != null && subscription.Customer.Reference != customerReference) ||
            (reference != null && subscription.Reference != reference) ||
            (handle != null && subscription.Product?.Handle != handle))
            throw InvalidResponse();
    }

    public static SubscriptionDetails MapSubscription(Subscription subscription)
    {
        if (subscription.Id is not > 0 || subscription.State == null || subscription.ProductPriceInCents is not >= 0
            || subscription.Currency is not { Length: 3 } || string.IsNullOrWhiteSpace(subscription.Product?.Handle)
            || string.IsNullOrWhiteSpace(subscription.Product.Name)
            || (subscription.State == SubscriptionState.Active && subscription.CurrentPeriodEndsAt == null))
            throw InvalidResponse();
        return new(subscription.Id.Value, subscription.Product.Handle, subscription.Product.Name,
            subscription.ProductPriceInCents.Value, subscription.Currency, subscription.State.Value,
            subscription.CurrentPeriodEndsAt);
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer?.Id is > 0 && customer.Reference == reference ? customer : throw InvalidResponse();

    private async Task<T?> ReadAsync<T>(Func<Task<T>> operation, bool allowMissing = false) where T : class
    {
        try { return await operation() ?? throw InvalidResponse(); }
        catch (ApiException ex) when (allowMissing && (int)ex.StatusCode == 404 && ex is not ResponseDeserializationException)
        { return null; }
        catch (SdkException ex)
        {
            var status = ex is ApiException api ? (int)api.StatusCode : (int?)null;
            logger.LogWarning("Maxio read {FailureKind} ({ProviderStatus}).", ex.GetType().Name, status);
            if (ex is SdkTimeoutException) throw new BillingException(504, "billing_timeout", "Billing did not respond in time.");
            if (ex is SdkConnectionException || status == 429)
                throw new BillingException(503, "billing_unavailable", "Billing is temporarily unavailable.");
            throw new BillingException(502, "billing_upstream_error", "Billing returned an unexpected response.");
        }
    }

    private static BillingException InvalidResponse() =>
        new(502, "billing_invalid_response", "Billing returned an incomplete or inconsistent response.");
}
