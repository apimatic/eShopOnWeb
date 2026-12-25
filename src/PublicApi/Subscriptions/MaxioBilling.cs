using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    public static bool ValidBaseUrl(string? url) => url is null ||
        (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
         (uri.Scheme == Uri.UriSchemeHttps || (uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) &&
         uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
         !url.Contains('{') && !url.Contains('}'));

    public void Configure(MaxioAdvancedBillingClientOptions options)
    {
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey, Password = "x" };
        options.Server.Production.Us.Site = Subdomain;
        if (BaseUrl is not null)
            options.Server.Production.Us.BaseUrl = BaseUrl;
        options.Timeout = TimeSpan.FromSeconds(4);
        options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(200) };
        options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
    }
}

public sealed record SubscriptionPlan(string ProductHandle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans, bool IsPartial);

public sealed record ShopperSubscription(int Id, string ProductHandle, string PlanName,
    long? PriceInCents, string? Currency, int? Interval, string? IntervalUnit, string? State,
    DateTimeOffset? NextBillingAt);

public sealed record MySubscriptionsResponse(IReadOnlyList<ShopperSubscription> Subscriptions,
    IReadOnlyList<string> PendingProductHandles);

internal sealed class BillingException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

internal sealed class MaxioBilling(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
    IHostEnvironment environment, ILogger<MaxioBilling> logger)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    public async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var site = (await ReadAsync("site", () => client.Sites.ReadSite(cancellationToken: ct)))?.Site;
        if (site?.Id is not > 0 || string.IsNullOrWhiteSpace(site.Currency) ||
            (settings.Value.BaseUrl is null && !string.Equals(site.Subdomain, settings.Value.Subdomain, StringComparison.OrdinalIgnoreCase)) ||
            (environment.IsDevelopment() && site.Test != true))
            throw InvalidResponse();
        return site;
    }

    public async Task<(IReadOnlyList<Product> Products, bool IsPartial)> ListEligiblePlansAsync(CancellationToken ct)
    {
        const int maxPages = 10;
        var plans = new Dictionary<string, Product>(StringComparer.Ordinal);
        for (int page = 1; page <= maxPages; page++)
        {
            var items = await ReadAsync("product-family", () => client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{settings.Value.ProductFamilyHandle}",
                    IncludeArchived = false,
                    Page = page,
                    PerPage = 100
                }, cancellationToken: ct));
            if (items is null)
                throw InvalidResponse();
            if (items.Count == 0)
                return (plans.Values.ToArray(), false);
            foreach (var item in items)
            {
                var p = item?.Product ?? throw InvalidResponse();
                if (p.ArchivedAt is null && p.RequireCreditCard != true && p.RequireBillingAddress != true &&
                    p.RequireShippingAddress != true && p.Handle is { Length: > 0 and <= 200 } &&
                    !string.IsNullOrWhiteSpace(p.Name) && p.PriceInCents is >= 0 && p.Interval is > 0 &&
                    p.IntervalUnit?.Value is "day" or "month")
                    plans.TryAdd(p.Handle, p);
            }
        }
        logger.LogWarning("Maxio plan catalog exceeded the page limit");
        return (plans.Values.ToArray(), true);
    }

    public Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct) =>
        ReadAsync<Customer?>("customer-lookup", async () =>
        {
            try
            {
                var response = await client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
                return VerifyCustomer(response?.Customer, reference);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<Subscription?> FindSubscriptionAsync(BillingReference key, CancellationToken ct) =>
        ReadAsync<Subscription?>("subscription-lookup", async () =>
        {
            try
            {
                var response = await client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = key.Reference }, cancellationToken: ct);
                return VerifySubscription(response?.Subscription, key);
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public async Task<IReadOnlyList<SubscriptionResponse>> ListSubscriptionsAsync(int customerId, CancellationToken ct) =>
        await ReadAsync("customer-subscriptions", () => client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct)) ?? throw InvalidResponse();

    // Only the enrollment workflow may call these methods, after it owns the persisted claim.
    public async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper" }
            }
        }, WriteOptions, cancellationToken: ct);
        return VerifyCustomer(response?.Customer, reference);
    }

    public async Task<Subscription> CreateSubscriptionAsync(BillingReference key, int? pricePointId, bool relationshipInvoicing, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    Reference = key.Reference,
                    CustomerId = key.CustomerId,
                    ProductHandle = key.ProductHandle,
                    PaymentCollectionMethod = relationshipInvoicing ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                    ProductPricePointId = pricePointId is > 0 ? pricePointId : null
                }
            }
        }, WriteOptions, cancellationToken: ct);
        return VerifySubscription(response?.Subscription, key);
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer?.Id is > 0 && customer.Reference == reference ? customer : throw InvalidResponse();

    private static Subscription VerifySubscription(Subscription? subscription, BillingReference key) =>
        subscription?.Id is > 0 && subscription.Reference == key.Reference &&
        subscription.Customer?.Id == key.CustomerId && subscription.Product?.Handle == key.ProductHandle
            ? subscription : throw InvalidResponse();

    public static ShopperSubscription ToShopperSubscription(Subscription subscription) =>
        new(subscription.Id!.Value, subscription.Product!.Handle!, subscription.Product.Name ?? subscription.Product.Handle!,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product.Interval,
            subscription.Product.IntervalUnit?.Value, subscription.State?.Value, subscription.NextAssessmentAt);

    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (SdkException ex)
        {
            int? status = ex is ApiException api ? (int)api.StatusCode : null;
            logger.LogWarning("Maxio read {Operation} failed ({Status}, {FailureType})", operation, status, ex.GetType().Name);
            throw status is 429 or 503 || ex is SdkConnectionException
                ? new BillingException(503, "Billing is temporarily unavailable.")
                : InvalidResponse();
        }
    }

    private static BillingException InvalidResponse() => new(502, "Billing returned an unusable response.");
}

internal sealed record BillingReference(string Reference, int? CustomerId, string? ProductHandle);
