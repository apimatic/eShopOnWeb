using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> options, BillingMode mode)
{
    private const int PerPage = 50;
    private const int MaxPages = 10;

    internal sealed record SiteBilling(string Currency, CollectionMethod CollectionMethod);

    public async Task<SiteBilling> VerifySiteAsync(CancellationToken ct)
    {
        var site = (await CallAsync(() => client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (site is null || site.Test != mode.RequireTestSite ||
            !string.Equals(site.Subdomain, options.Value.Subdomain, StringComparison.OrdinalIgnoreCase) ||
            site.Currency is not { Length: 3 } currency)
            throw new BillingFailure(502, "The configured billing site could not be verified.");
        return new(currency, site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice);
    }

    public async Task<SubscriptionPlansResponse> ListPlansAsync(string currency, CancellationToken ct)
    {
        var products = await ReadPagesAsync((page, token) => CallAsync(() => client.Products.ListProducts(new()
        {
            Page = page, PerPage = PerPage, IncludeArchived = false
        }, cancellationToken: token)), row => (row?.Product?.Id, row?.Product?.Handle), ct);

        var offers = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        foreach (var row in products.Items)
        {
            var p = row?.Product ?? throw BadResponse();
            if (p.ProductFamily?.Handle != options.Value.ProductFamilyHandle || p.ArchivedAt is not null ||
                p.RequireCreditCard != false || p.Taxable != false || p.InitialChargeInCents > 0 || p.TrialInterval > 0 ||
                p.TrialPriceInCents > 0 || p.ExpirationInterval > 0 ||
                (p.ExpirationIntervalUnit is not null && p.ExpirationIntervalUnit != ExpirationIntervalUnit.Never)) continue;
            if (p.Handle is not { Length: > 0 and <= 255 } handle || string.IsNullOrWhiteSpace(p.Name) ||
                p.PriceInCents is not >= 0 || p.Interval is not > 0 || p.IntervalUnit?.IsKnownValue() != true) continue;
            var offer = new SubscriptionPlan(handle, p.Name, p.PriceInCents.Value, currency, p.Interval.Value, p.IntervalUnit.Value);
            if (!offers.TryAdd(handle, offer) && offers[handle] != offer) throw BadResponse();
        }
        return new(offers.Values.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToArray(), products.IsPartial);
    }

    public async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await CallAsync(() => client.Customers.ReadCustomerByReference(new() { Reference = reference },
            cancellationToken: ct), notFoundIsNull: true);
        return result is null ? null : VerifyCustomer(result.Customer, reference);
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var result = await CallAsync(() => client.Customers.CreateCustomer(new()
        {
            Body = new()
            {
                Customer = new() { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference }
            }
        }, requestOptions: new() { MaxRetries = 0 }, cancellationToken: ct));
        return VerifyCustomer(result.Customer, reference);
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var result = await CallAsync(() => client.Subscriptions.FindSubscription(new() { Reference = reference },
            cancellationToken: ct), notFoundIsNull: true);
        return result is null ? null : result.Subscription ?? throw BadResponse();
    }

    public async Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CollectionMethod collectionMethod, CancellationToken ct)
    {
        var result = await CallAsync(() => client.Subscriptions.CreateSubscription(new()
        {
            Body = new() { Subscription = new() { CustomerId = customerId, ProductHandle = planHandle, Reference = reference,
                PaymentCollectionMethod = collectionMethod, ReceivesInvoiceEmails = mode.RequireTestSite ? "false" : null } }
        }, requestOptions: new() { MaxRetries = 0 }, cancellationToken: ct));
        return result.Subscription ?? throw BadResponse();
    }

    public async Task<BillingPage<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var rows = await ReadPagesAsync((page, token) => CallAsync(() => client.Subscriptions.ListSubscriptions(new()
        {
            CustomerId = customerId, Page = page, PerPage = PerPage, Sort = SubscriptionSort.Id
        }, cancellationToken: token)), row => row?.Subscription?.Id, ct);
        var items = rows.Items.Select(row => row?.Subscription ?? throw BadResponse()).ToArray();
        // Do not trust a provider-side filter as the authorization boundary.
        if (items.Any(item => item.Customer?.Id != customerId || item.Id is not > 0)) throw BadResponse();
        return new(items.DistinctBy(s => s.Id).ToArray(), rows.IsPartial);
    }

    public static SubscriptionDetails Project(Subscription subscription)
    {
        if (subscription.Id is not > 0 || subscription.Product?.Handle is not { Length: > 0 } handle)
            throw BadResponse();
        return new(subscription.Id.Value, handle, subscription.Product.Name ?? handle,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State?.Value, subscription.NextAssessmentAt);
    }

    private static int VerifyCustomer(Customer? customer, string reference) =>
        customer?.Id is > 0 && customer.Reference == reference ? customer.Id.Value : throw BadResponse();

    public static BillingFailure BadResponse() => new(502, "The billing provider returned data that could not be verified.");

    private static async Task<BillingPage<T>> ReadPagesAsync<T, TKey>(
        Func<int, CancellationToken, Task<IReadOnlyList<T>>> fetch, Func<T, TKey> key, CancellationToken ct)
    {
        var results = new List<T>();
        var seen = new HashSet<TKey>();
        var partial = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var rows = await fetch(page, ct);
            if (rows.Count == 0) return new(results, partial);
            var progressed = false;
            foreach (var row in rows)
            {
                if (seen.Add(key(row))) progressed = true;
                else partial = true;
                results.Add(row);
            }
            if (!progressed) break;
        }
        return new(results, true);
    }

    private static async Task<T> CallAsync<T>(Func<Task<T>> call, bool notFoundIsNull = false) where T : class
    {
        try { return await call() ?? throw BadResponse(); }
        catch (ResponseDeserializationException ex) { throw Translate(ex.StatusCode); }
        catch (ApiException ex) when (notFoundIsNull && ex.StatusCode == HttpStatusCode.NotFound) { return null!; }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out _))
        {
            throw new BillingFailure(422, "The billing provider declined this enrollment.", (int)ex.StatusCode, definitive: true);
        }
        catch (ApiException ex) { throw Translate(ex.StatusCode); }
        catch (SdkTimeoutException) { throw new BillingFailure(504, "The billing provider did not respond in time."); }
        catch (SdkConnectionException) { throw new BillingFailure(503, "The billing provider is temporarily unreachable."); }
        catch (SdkException) { throw new BillingFailure(502, "The billing provider could not process the request."); }
    }

    private static BillingFailure Translate(HttpStatusCode status) => (int)status switch
    {
        429 => new(503, "The billing provider is temporarily unavailable.", (int)status),
        408 or 504 => new(504, "The billing provider did not respond in time.", (int)status),
        400 or 401 or 403 or 404 or 405 or 415 => new(502, "The billing provider refused the request.", (int)status, definitive: true),
        _ => new(502, "The billing provider could not process the request.", (int)status)
    };
}
