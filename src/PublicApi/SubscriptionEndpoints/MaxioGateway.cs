using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record ShopperSubscription(int Id, string PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string? State, DateTimeOffset? NextBillingDate, int? Interval, string? IntervalUnit);

public sealed record BillingList<T>(IReadOnlyList<T> Items, bool IsTruncated);

internal sealed class BillingFailure(int status, string message, bool definitelyRejected = false) : Exception(message)
{
    public int Status { get; } = status;
    public bool DefinitelyRejected { get; } = definitelyRejected;
    public static BillingFailure InvalidProviderResponse() => new(502, "The billing provider returned an incomplete or inconsistent result.");
}

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings, ILogger<MaxioGateway> log)
{
    private const int PageSize = 200;
    private const int MaxPages = 10;

    public async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var site = (await CallAsync("ReadSite", () => client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (site is null || !string.Equals(site.Subdomain, settings.Subdomain, StringComparison.OrdinalIgnoreCase) ||
            (settings.RequireSandbox && site.Test != true))
            throw new BillingFailure(502, "The billing site does not match this deployment's configuration.");
        return site;
    }

    public static CollectionMethod ManualCollection(Site site) => site.RelationshipInvoicingEnabled switch
    {
        true => CollectionMethod.Remittance,
        false => CollectionMethod.Invoice,
        _ when site.DefaultPaymentCollectionMethod == CollectionMethod.Remittance.Value => CollectionMethod.Remittance,
        _ when site.DefaultPaymentCollectionMethod == CollectionMethod.Invoice.Value => CollectionMethod.Invoice,
        _ => throw new BillingFailure(502, "The billing site does not identify a supported invoice collection mode.")
    };

    public async Task<BillingList<SubscriptionPlan>> GetOffersAsync(Site site, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(site.Currency)) throw BillingFailure.InvalidProviderResponse();
        var offers = new List<SubscriptionPlan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await CallAsync("ListProductsForProductFamily", () => client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{settings.ProductFamilyHandle}", IncludeArchived = false, Page = page, PerPage = PageSize
                }, cancellationToken: ct));
            if (products.Count == 0) return new(offers, false);
            foreach (var envelope in products)
            {
                var product = envelope?.Product;
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || !seen.Add(product.Handle) ||
                    (product.ProductFamily?.Handle is { } family && family != settings.ProductFamilyHandle))
                    throw BillingFailure.InvalidProviderResponse();
                if (product.ArchivedAt is not null || product.RequireCreditCard == true || product.RequireBillingAddress == true ||
                    product.RequireShippingAddress == true || product.Taxable == true || product.TrialInterval is > 0 ||
                    product.TrialPriceInCents is > 0 || product.InitialChargeInCents is > 0 || product.ExpirationInterval is > 0)
                    continue;
                if (string.IsNullOrWhiteSpace(product.Name) || product.PriceInCents is not >= 0 || product.Interval is not > 0 ||
                    product.IntervalUnit?.IsKnownValue() != true) throw BillingFailure.InvalidProviderResponse();
                offers.Add(new(product.Handle, product.Name, product.Description, product.PriceInCents.Value,
                    site.Currency, product.Interval.Value, product.IntervalUnit.Value));
            }
        }
        log.LogWarning("Billing product list reached its page limit");
        return new(offers, true);
    }

    public async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await CallAsync("ReadCustomerByReference", () => client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), allowMissing: true);
            return CustomerId(result.Customer, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex is not ResponseDeserializationException)
        {
            return null;
        }
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var result = await CallAsync("CreateCustomer", () => client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference }
            }
        }, cancellationToken: ct));
        return CustomerId(result.Customer, reference);
    }

    public async Task<ShopperSubscription?> FindSubscriptionAsync(string reference, int customerId, string plan, CancellationToken ct)
    {
        try
        {
            var result = await CallAsync("FindSubscription", () => client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct), allowMissing: true);
            return VerifySubscription(result.Subscription, reference, customerId, plan);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex is not ResponseDeserializationException)
        {
            return null;
        }
    }

    public async Task<ShopperSubscription> CreateSubscriptionAsync(string reference, string customerReference, int customerId,
        string plan, CollectionMethod collection, CancellationToken ct)
    {
        var result = await CallAsync("CreateSubscription", () => client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    Reference = reference, CustomerReference = customerReference, ProductHandle = plan, PaymentCollectionMethod = collection
                }
            }
        }, cancellationToken: ct));
        return VerifySubscription(result.Subscription, reference, customerId, plan);
    }

    public async Task<BillingList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var subscriptions = new List<Subscription>();
        var seen = new HashSet<int>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var results = await CallAsync("ListSubscriptions", () => client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId, Page = page, PerPage = PageSize, Sort = SubscriptionSort.Id, Direction = SortingDirection.Asc
            }, cancellationToken: ct));
            if (results.Count == 0) return new(subscriptions, false);
            foreach (var envelope in results)
            {
                var subscription = envelope?.Subscription;
                if (subscription?.Customer?.Id != customerId || subscription.Id is not > 0 || !seen.Add(subscription.Id.Value))
                    throw BillingFailure.InvalidProviderResponse();
                subscriptions.Add(subscription);
            }
        }
        log.LogWarning("Billing subscription list reached its page limit");
        return new(subscriptions, true);
    }

    public static ShopperSubscription VerifySubscription(Subscription? subscription, string reference, int customerId, string plan)
    {
        if (subscription?.Id is not > 0 || subscription.Customer?.Id != customerId || subscription.Reference != reference ||
            subscription.Product?.Handle != plan) throw BillingFailure.InvalidProviderResponse();
        return new(subscription.Id.Value, plan, subscription.Product.Name, subscription.ProductPriceInCents, subscription.Currency,
            subscription.State?.Value, subscription.NextAssessmentAt, subscription.Product.Interval, subscription.Product.IntervalUnit?.Value);
    }

    private static int CustomerId(Customer? customer, string reference) => customer?.Id is > 0 && customer.Reference == reference
        ? customer.Id.Value : throw BillingFailure.InvalidProviderResponse();

    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call, bool allowMissing = false)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            var result = await call();
            log.LogInformation("Billing {Operation} completed in {ElapsedMs} ms", operation, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return result;
        }
        catch (ApiException ex) when (allowMissing && ex.StatusCode == HttpStatusCode.NotFound && ex is not ResponseDeserializationException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            var status = (int?)(ex as ApiException)?.StatusCode;
            log.LogWarning("Billing {Operation} returned {Status} ({ErrorType})", operation, status, ex.GetType().Name);
            throw ex switch
            {
                ResponseDeserializationException => BillingFailure.InvalidProviderResponse(),
                SdkTimeoutException => new BillingFailure(504, "The billing provider did not respond in time."),
                SdkConnectionException => new BillingFailure(503, "The billing provider is temporarily unavailable."),
                AuthSchemeException => new BillingFailure(502, "The billing provider could not authenticate this application.", true),
                _ when status is 401 or 403 => new BillingFailure(502, "The billing provider refused this application's credentials.", true),
                _ when status is 408 or 425 or 429 or >= 500 => new BillingFailure(503, "The billing provider is temporarily unavailable."),
                _ => new BillingFailure(502, "The billing provider did not confirm the operation.")
            };
        }
    }
}
