using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit);
public sealed record SubscriptionPlans(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);
public sealed record ShopperSubscription(int Id, string PlanHandle, string PlanName, long PriceInCents, string Currency,
    string State, DateTimeOffset? NextBillingDate);
public sealed record MySubscriptions(IReadOnlyList<ShopperSubscription> Subscriptions, IReadOnlyList<string> PendingPlanHandles);
public sealed record PendingSubscription(string Status, string PlanHandle);
internal sealed record BillingSite(string Key, string Currency, CollectionMethod PaymentCollectionMethod);

internal sealed class BillingProblem(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
    // Only these responses to a create prove this particular dispatch was rejected.
    public bool IsDefiniteRefusal { get; init; }
    public static BillingProblem InvalidProviderResponse() => new(502, "Billing returned an unexpected response.");
}

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings, IHostEnvironment environment,
    ILogger<MaxioGateway> log)
{
    private static readonly RequestOptions NoWriteRetries = new() { MaxRetries = 0 };

    public async Task<BillingSite> ReadSiteAsync(CancellationToken ct)
    {
        var site = (await CallAsync("read-site", ct, () => client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (site is not { Id: > 0, Test: not null } || string.IsNullOrWhiteSpace(site.Subdomain) ||
            (settings.BaseUrl is null && !string.Equals(site.Subdomain, settings.Subdomain, StringComparison.OrdinalIgnoreCase)) ||
            ((environment.IsDevelopment() || environment.IsEnvironment("Testing")) && site.Test != true) ||
            !ValidCurrency(site.Currency))
        {
            log.LogError("Maxio site identity, mode or currency failed validation.");
            throw BillingProblem.InvalidProviderResponse();
        }
        var siteKey = SubscriptionBilling.Reference("site", site.Id.Value.ToString(CultureInfo.InvariantCulture), site.Subdomain.ToLowerInvariant());
        return new(siteKey[5..], site.Currency!, site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice);
    }

    public async Task<SubscriptionPlans> ListPlansAsync(BillingSite site, CancellationToken ct)
    {
        const int pageSize = 20;
        const int maxPages = 10;
        var plans = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        var seen = new HashSet<int>();
        var complete = false;
        for (var page = 1; page <= maxPages; page++)
        {
            var products = await CallAsync("list-plans", ct, () => client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{settings.ProductFamilyHandle}", IncludeArchived = false,
                    Page = page, PerPage = pageSize
                }, cancellationToken: ct));
            if (products is null || products.Any(x => x?.Product?.Id is null or <= 0))
                throw BillingProblem.InvalidProviderResponse();
            if (products.Any(x => !seen.Add(x.Product.Id!.Value))) break;
            foreach (var item in products)
            {
                var p = item.Product;
                if (p is { ArchivedAt: null, RequireCreditCard: false, PriceInCents: >= 0, Interval: > 0 } &&
                    p.IntervalUnit?.IsKnownValue() == true && ValidHandle(p.Handle) && !string.IsNullOrWhiteSpace(p.Name) &&
                    (p.ProductFamily?.Handle is null || p.ProductFamily.Handle == settings.ProductFamilyHandle))
                {
                    if (!plans.TryAdd(p.Handle!, new(p.Handle!, p.Name, p.PriceInCents.Value, site.Currency,
                        p.Interval.Value, p.IntervalUnit.Value))) throw BillingProblem.InvalidProviderResponse();
                }
            }
            if (products.Count < pageSize)
            {
                complete = true;
                break;
            }
        }
        if (!complete) log.LogWarning("Maxio plan listing did not reach its end.");
        return new(plans.Values.OrderBy(x => x.PriceInCents).ThenBy(x => x.Handle, StringComparer.Ordinal).ToArray(), complete);
    }

    public async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await CallAsync("find-customer", ct, () => client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), allowNotFound: true);
            return CustomerId(result.Customer, reference);
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, string displayName, CancellationToken ct)
    {
        using var dispatch = new MaxioSingleSend();
        var result = await CallAsync("create-customer", ct, () => client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = displayName, LastName = "Shopper", Email = email, Reference = reference }
            }
        }, NoWriteRetries, ct));
        return CustomerId(result.Customer, reference);
    }

    public async Task<ShopperSubscription?> FindSubscriptionAsync(string reference, int customerId, string customerReference,
        string family, string plan, CancellationToken ct)
    {
        try
        {
            var result = await CallAsync("find-subscription", ct, () => client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct), allowNotFound: true);
            return MapSubscription(result.Subscription, reference, customerId, customerReference, family, plan);
        }
        catch (ApiException<FindSubscriptionError> ex) when ((int)ex.StatusCode == 404 && ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    public async Task<ShopperSubscription> CreateSubscriptionAsync(string reference, int customerId, string customerReference,
        string family, string plan, CollectionMethod paymentCollectionMethod, CancellationToken ct)
    {
        using var dispatch = new MaxioSingleSend();
        var result = await CallAsync("create-subscription", ct, () => client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan, CustomerId = customerId, Reference = reference,
                        PaymentCollectionMethod = paymentCollectionMethod
                    }
                }
            }, NoWriteRetries, ct));
        return MapSubscription(result.Subscription, reference, customerId, customerReference, family, plan);
    }

    public async Task<IReadOnlyList<SubscriptionResponse>> ListSubscriptionsAsync(int customerId, CancellationToken ct) =>
        await CallAsync("list-subscriptions", ct, () => client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));

    public static ShopperSubscription MapSubscription(Subscription? item, string reference, int customerId, string customerReference,
        string family, string plan)
    {
        if (item is not { Id: > 0, ProductPriceInCents: >= 0 } || item.Reference != reference ||
            CustomerId(item.Customer, customerReference) != customerId || item.Product?.Handle != plan ||
            item.Product.ProductFamily?.Handle != family || string.IsNullOrWhiteSpace(item.Product.Name) ||
            !ValidCurrency(item.Currency) || string.IsNullOrWhiteSpace(item.State?.Value)) throw BillingProblem.InvalidProviderResponse();
        return new(item.Id.Value, plan, item.Product.Name, item.ProductPriceInCents.Value, item.Currency!, item.State.Value,
            item.NextAssessmentAt);
    }

    public static bool ValidHandle(string? handle) => !string.IsNullOrWhiteSpace(handle) && handle.Length <= 255 &&
        handle == handle.Trim() && !handle.Any(char.IsControl);

    private static bool ValidCurrency(string? currency) => currency is { Length: 3 } && currency.All(c => c is >= 'A' and <= 'Z');

    private static int CustomerId(Customer? customer, string reference) => customer is { Id: > 0 } && customer.Reference == reference
        ? customer.Id.Value : throw BillingProblem.InvalidProviderResponse();

    private async Task<T> CallAsync<T>(string operation, CancellationToken ct, Func<Task<T>> call, bool allowNotFound = false)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await call();
            log.LogInformation("Maxio {Operation} succeeded in {ElapsedMs} ms", operation, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return result;
        }
        catch (ApiException ex) when (allowNotFound && (int)ex.StatusCode == 404 && ex is not ResponseDeserializationException)
        {
            log.LogInformation("Maxio {Operation} returned not found", operation);
            throw;
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            log.LogWarning("Maxio {Operation} returned status {Status} ({ErrorKind})", operation, status, ex.GetType().Name);
            throw status switch
            {
                422 when operation is "create-subscription" or "create-customer" =>
                    new BillingProblem(422, "Billing declined the enrollment.") { IsDefiniteRefusal = true },
                401 or 403 => new BillingProblem(502, "Billing credentials were rejected.") { IsDefiniteRefusal = true },
                408 or 425 or 429 or 503 => new BillingProblem(503, "Billing is temporarily unavailable."),
                _ => BillingProblem.InvalidProviderResponse()
            };
        }
        catch (AuthSchemeException)
        {
            log.LogError("Maxio credentials could not be applied for {Operation}", operation);
            throw new BillingProblem(502, "Billing credentials are unavailable.") { IsDefiniteRefusal = true };
        }
        catch (SdkTimeoutException)
        {
            log.LogWarning("Maxio {Operation} timed out", operation);
            throw new BillingProblem(504, "Billing did not respond in time.");
        }
        catch (MaxioSingleSend.SendRefusedException)
        {
            log.LogError("Maxio {Operation} attempted an unauthorized send", operation);
            throw BillingProblem.InvalidProviderResponse();
        }
        catch (SdkException ex)
        {
            log.LogWarning("Maxio {Operation} failed ({ErrorKind})", operation, ex.GetType().Name);
            throw new BillingProblem(503, "Billing is temporarily unavailable.");
        }
    }
}
