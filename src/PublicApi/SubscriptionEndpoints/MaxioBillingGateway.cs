using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioBillingGateway(MaxioAdvancedBillingClient client, BillingConfiguration settings,
    IHostEnvironment environment, ILogger<MaxioBillingGateway> logger)
{
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };
    private const int PageSize = 100;
    private const int MaxPages = 10;

    public async Task<(SubscriptionPlans Plans, CollectionMethod CollectionMethod)> ReadCatalogAsync(CancellationToken ct)
    {
        var site = (await CallAsync("read site", () => client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (site is null || string.IsNullOrWhiteSpace(site.Currency) ||
            (settings.BaseUrl is null && !string.Equals(site.Subdomain, settings.Subdomain, StringComparison.OrdinalIgnoreCase)) ||
            ((environment.IsDevelopment() || environment.IsEnvironment("Testing")) && site.Test != true))
            throw BillingFailure.Unavailable();

        // No card is captured by this flow. Bill by invoice instead of attempting an automatic collection.
        var collection = site.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
        var items = new List<SubscriptionPlan>();
        var handles = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= MaxPages; page++)
        {
            var results = await CallAsync("list products", () => client.Products.ListProducts(new ListProductsRequest
            {
                Page = page, PerPage = PageSize, IncludeArchived = false
            }, cancellationToken: ct));
            if (results.Count == 0) return (new SubscriptionPlans(items, true), collection);
            foreach (var result in results)
            {
                var product = result?.Product;
                if (product is null || product.ProductFamily is not { ArchivedAt: null } family ||
                    family.Handle != settings.ProductFamilyHandle || product.ArchivedAt.HasValue)
                    continue;
                if (product.Handle is not { Length: > 0 and <= 255 } handle || string.IsNullOrWhiteSpace(product.Name) ||
                    product.PriceInCents is not >= 0 || product.Interval is not > 0 || product.IntervalUnit is null ||
                    product.RequireCreditCard != false || product.RequireBillingAddress == true ||
                    product.RequireShippingAddress == true || product.Taxable == true || product.InitialChargeInCents is > 0 ||
                    product.TrialInterval is > 0 || product.ExpirationInterval is > 0)
                    continue;
                if (!handles.Add(handle)) return (new SubscriptionPlans(items, false), collection);
                items.Add(new SubscriptionPlan(handle, product.Name, product.PriceInCents.Value, site.Currency,
                    product.Interval.Value, product.IntervalUnit.Value));
            }
        }
        logger.LogWarning("Maxio product listing reached its page limit.");
        return (new SubscriptionPlans(items, false), collection);
    }

    public async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await CallAsync("find customer", () => client.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), allowNotFound: true);
        return response is null ? null : CustomerId(response.Customer, reference);
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await CallAsync("create customer", () => client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference }
            }
        }, WriteOnce, cancellationToken: ct));
        return CustomerId(response.Customer, reference);
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId, string handle, CancellationToken ct)
    {
        var response = await CallAsync("find subscription", () => client.Subscriptions.FindSubscription(
            new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct), allowNotFound: true);
        return response is null ? null : VerifySubscription(response.Subscription, reference, customerId, handle);
    }

    public async Task<Subscription> CreateSubscriptionAsync(string reference, int customerId, string handle,
        CollectionMethod collection, CancellationToken ct)
    {
        var response = await CallAsync("create subscription", () => client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    Reference = reference, CustomerId = customerId, ProductHandle = handle, PaymentCollectionMethod = collection
                }
            }
        }, WriteOnce, cancellationToken: ct));
        return VerifySubscription(response.Subscription, reference, customerId, handle);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await CallAsync("list customer subscriptions", () => client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        var subscriptions = new List<Subscription>(items.Count);
        foreach (var item in items)
        {
            var subscription = item?.Subscription;
            if (subscription?.Id is not > 0 || (subscription.Customer?.Id is int actual && actual != customerId))
                throw BillingFailure.Unavailable();
            subscriptions.Add(subscription);
        }
        return subscriptions;
    }

    public static SubscriptionView ToView(Subscription subscription) => new(subscription.Id!.Value,
        subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
        subscription.Currency, subscription.State?.Value, subscription.CurrentPeriodEndsAt);

    private static int CustomerId(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer.Id.Value : throw BillingFailure.Unavailable();

    private static Subscription VerifySubscription(Subscription? subscription, string reference, int customerId, string handle) =>
        subscription is { Id: > 0 } && subscription.Reference == reference && subscription.Customer?.Id == customerId &&
        subscription.Product?.Handle == handle ? subscription : throw BillingFailure.Unavailable();

    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call, bool allowNotFound = false)
    {
        try
        {
            var result = await call();
            return result is null ? throw BillingFailure.Unavailable() : result;
        }
        catch (ApiException ex) when (allowNotFound && ex is not ResponseDeserializationException && ex.StatusCode == HttpStatusCode.NotFound)
        {
            return default!;
        }
        catch (SdkException ex)
        {
            var status = ex is ApiException api ? (int?)api.StatusCode : null;
            logger.LogWarning("Maxio operation {Operation} returned {Status} ({FailureKind}).", operation, status, ex.GetType().Name);
            // Only an explicit request/auth refusal is safe to release without operator review. A 422
            // can also describe a post-create failure, and a timeout / malformed 2xx is always ambiguous.
            throw new BillingFailure(status is 429 || ex is SdkConnectionException ? 503 : 502,
                definitiveRefusal: status is 400 or 401 or 403 or 404 or 405 or 415 || ex is AuthSchemeException);
        }
    }
}
