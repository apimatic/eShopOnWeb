using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string PlanHandle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit);
public sealed record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Items, bool IsPartial);
public sealed record ShopperSubscription(int Id, string PlanHandle, string? Name, long? PriceInCents, string? Currency,
    string? State, DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt);
public sealed record ShopperSubscriptionList(IReadOnlyList<ShopperSubscription> Items, bool ReconciliationPending);

internal sealed record BillingSite(string Name, string Currency, MaxioAdvancedBilling.Models.Enums.CollectionMethod CollectionMethod);
internal sealed class BillingUnavailable(int status, string message, bool refused = false) : Exception(message)
{
    public int Status { get; } = status;
    public bool Refused { get; } = refused;
}

internal sealed class MaxioGateway(MaxioAdvancedBilling.MaxioAdvancedBillingClient client,
    IOptions<MaxioSettings> settings, BillingRuntime runtime, ILogger<MaxioGateway> logger)
{
    private static readonly MaxioAdvancedBilling.Core.RequestOptions NoRetry = new() { MaxRetries = 0 };

    internal async Task<BillingSite> ReadSiteAsync(CancellationToken ct)
    {
        if (!settings.Value.Enabled) throw new BillingUnavailable(503, "Subscription billing is not configured.");
        var response = await CallAsync("ReadSite", token => client.Sites.ReadSite(cancellationToken: token), ct);
        if (response?.Site is not { } site || !MaxioSettings.IsSite(site.Subdomain) ||
            !IsCurrency(site.Currency) || (runtime.SandboxOnly && site.Test != true) ||
            (settings.Value.BaseUrl is null && !string.Equals(settings.Value.Subdomain, site.Subdomain, StringComparison.OrdinalIgnoreCase)))
        {
            logger.LogError("Maxio site identity, currency, or sandbox safety check failed");
            throw InvalidResponse();
        }
        return new BillingSite(site.Subdomain!.ToLowerInvariant(), site.Currency!,
            site.RelationshipInvoicingEnabled == true
                ? MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                : MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice);
    }

    internal async Task<SubscriptionPlanList> GetOfferSetAsync(BillingSite site, CancellationToken ct)
    {
        var items = new List<SubscriptionPlan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= 10; page++)
        {
            var response = await CallAsync("ListProductsForProductFamily", token => client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + settings.Value.ProductFamilyHandle,
                    Page = page, PerPage = 50, IncludeArchived = false
                }, cancellationToken: token), ct);
            if (response is null) throw InvalidResponse();
            if (response.Count == 0) return new SubscriptionPlanList(items, false);
            foreach (var entry in response)
            {
                var product = entry?.Product ?? throw InvalidResponse();
                if (product.ArchivedAt is not null || product.RequireCreditCard != false || product.Taxable == true ||
                    product.TrialInterval > 0 || product.InitialChargeInCents > 0 || product.ExpirationInterval > 0 ||
                    !MaxioSettings.IsHandle(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
                    product.PriceInCents is not >= 0 || product.Interval is not > 0 || product.IntervalUnit?.IsKnownValue() != true)
                    continue;
                if (seen.Add(product.Handle!))
                    items.Add(new SubscriptionPlan(product.Handle!, product.Name!, product.PriceInCents.Value,
                        site.Currency, product.Interval.Value, product.IntervalUnit.Value));
            }
        }
        return new SubscriptionPlanList(items, true);
    }

    internal async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await CallAsync("ReadCustomerByReference", token => client.Customers.ReadCustomerByReference(
            new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
            cancellationToken: token), ct, missingIsNull: true);
        return response is null ? null : CheckCustomer(response, reference);
    }

    internal async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await CallAsync("CreateCustomer", token => SingleBillingSendHandler.OnceAsync(() => client.Customers.CreateCustomer(
            new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                {
                    Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                        { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference }
                }
            }, NoRetry, token)), ct, write: true);
        return CheckCustomer(response, reference);
    }

    internal async Task<ShopperSubscription?> FindSubscriptionAsync(int customerId, string customerReference, string reference, CancellationToken ct)
    {
        var response = await CallAsync("ListCustomerSubscriptions", token => client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: token), ct);
        if (response is null) throw InvalidResponse();
        ShopperSubscription? match = null;
        foreach (var row in response)
        {
            var subscription = row?.Subscription ?? throw InvalidResponse();
            if (!string.Equals(subscription.Reference, reference, StringComparison.Ordinal)) continue;
            if (match is not null) throw InvalidResponse();
            match = CheckSubscription(subscription, customerId, customerReference, reference, null, false);
        }
        return match;
    }

    internal async Task<ShopperSubscription> CreateSubscriptionAsync(BillingSite site, int customerId, string customerReference,
        string reference, string handle, CancellationToken ct)
    {
        var response = await CallAsync("CreateSubscription", token => SingleBillingSendHandler.OnceAsync(() => client.Subscriptions.CreateSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                {
                    Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                        { CustomerId = customerId, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = site.CollectionMethod }
                }
            }, NoRetry, token)), ct, write: true);
        return CheckSubscription(response?.Subscription, customerId, customerReference, reference, handle, true);
    }

    private static int CheckCustomer(MaxioAdvancedBilling.Models.CustomerResponse? response, string reference) =>
        response?.Customer is { Id: > 0 } customer && customer.Reference == reference ? customer.Id.Value : throw InvalidResponse();

    private static ShopperSubscription CheckSubscription(MaxioAdvancedBilling.Models.Subscription? sub, int customerId,
        string customerReference, string reference, string? handle, bool mustIncludeCustomer)
    {
        if (sub?.Id is not > 0 || sub.Reference != reference || sub.Product?.Handle is not { } plan ||
            !MaxioSettings.IsHandle(plan) || (handle is not null && plan != handle) ||
            (mustIncludeCustomer && sub.Customer?.Id != customerId) ||
            (sub.Customer?.Id is { } id && id != customerId) ||
            (sub.Customer?.Reference is { } owner && owner != customerReference))
            throw InvalidResponse();
        return new ShopperSubscription(sub.Id.Value, plan, sub.Product.Name, sub.ProductPriceInCents, sub.Currency,
            sub.State?.Value, sub.NextAssessmentAt, sub.CurrentPeriodEndsAt);
    }

    private static bool IsCurrency(string? currency) => currency is { Length: 3 } &&
        currency[0] is >= 'A' and <= 'Z' && currency[1] is >= 'A' and <= 'Z' && currency[2] is >= 'A' and <= 'Z';

    internal static BillingUnavailable InvalidResponse() => new(502, "Maxio returned an unexpected response.");

    private async Task<T?> CallAsync<T>(string operation, Func<CancellationToken, Task<T>> action, CancellationToken ct,
        bool missingIsNull = false, bool write = false) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await action(timeout.Token);
            logger.LogInformation("Maxio {Operation} answered in {ElapsedMs} ms", operation, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            // A null 2xx response is not a documented lookup miss.
            return response ?? throw InvalidResponse();
        }
        catch (ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> ex)
            when (missingIsNull && ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            logger.LogWarning("Maxio {Operation} returned HTTP {UpstreamStatus} ({ErrorType})", operation, status, ex.GetType().Name);
            var refused = write && status is 400 or 401 or 403 or 404;
            if (refused && status == 400) throw new BillingUnavailable(422, "Maxio declined the billing request.", true);
            if (status is 408 or 425 or 429 or >= 500) throw new BillingUnavailable(503, "Maxio is temporarily unavailable.");
            throw new BillingUnavailable(502, "Maxio could not complete the billing request.", refused);
        }
        catch (AuthSchemeException)
        {
            logger.LogError("Maxio {Operation} could not apply its configured credential", operation);
            throw new BillingUnavailable(502, "Maxio authentication failed.", write);
        }
        catch (Exception ex) when (ex is SdkException or BillingSendBlockedException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Operation} did not return a usable response ({ErrorType})", operation, ex.GetType().Name);
            throw new BillingUnavailable(503, "Maxio is temporarily unavailable.");
        }
    }
}
