using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio Advanced Billing client, written against the OpenAPI specification in maxio-spec/.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200;
    private const string SITE_CACHE_KEY = "maxio-site";
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IMemoryCache cache, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _cache = cache;
        _settings = settings.Value;
        _logger = logger;
    }

    // listProductsForProductFamily
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var siteTask = GetSiteAsync(cancellationToken);
        var productsTask = ListProductsAsync(cancellationToken);
        await Task.WhenAll(siteTask, productsTask);

        var currency = siteTask.Result?.Currency;
        return productsTask.Result
            // Plans are addressed by handle, so a product without one cannot be offered.
            .Where(p => p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => ToPlan(p, currency))
            .OrderBy(p => p.Price).ThenBy(p => p.Handle, StringComparer.Ordinal)
            .ToList();
    }

    // readCustomerByReference
    public async Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken)
    {
        var response = await GetOrDefaultAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}", cancellationToken);
        return response?.Customer.Id;
    }

    // createCustomer
    public async Task<long> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        var request = new CreateCustomerRequest(
            new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var response = await PostAsync<CreateCustomerRequest, CustomerResponse>("customers.json", request, cancellationToken);
        return response.Customer.Id;
    }

    // listCustomerSubscriptions
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var response = await GetAsync<List<SubscriptionResponse>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return response.Select(r => ToSubscription(r.Subscription)).ToList();
    }

    // findSubscription
    public async Task<CustomerSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken)
    {
        var response = await GetOrDefaultAsync<SubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(subscriptionReference)}", cancellationToken);
        return response == null ? null : ToSubscription(response.Subscription);
    }

    // createSubscription
    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan, string subscriptionReference,
        CancellationToken cancellationToken)
    {
        // No card is captured, so "automatic" collection (the usual site default) would be refused for want of a
        // payment method. Bill by invoice instead; what that is called depends on the site's invoicing architecture.
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

        var request = new CreateSubscriptionRequest(
            new CreateSubscription(plan.Handle, customerId, subscriptionReference, collectionMethod));
        var response = await PostAsync<CreateSubscriptionRequest, SubscriptionResponse>("subscriptions.json", request, cancellationToken);
        return ToSubscription(response.Subscription);
    }

    private async Task<List<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ProductResponse>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PAGE_SIZE}", cancellationToken);
            products.AddRange(batch.Select(r => r.Product));
            if (batch.Count < PAGE_SIZE)
            {
                return products;
            }
        }
    }

    // readSite. Products carry no currency of their own; they are priced in the site's. That is not worth failing
    // over, so callers get null while the site cannot be read.
    private async Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SITE_CACHE_KEY, out MaxioSite? cached))
        {
            return cached;
        }

        try
        {
            var response = await GetAsync<SiteResponse>("site.json", cancellationToken);
            return _cache.Set(SITE_CACHE_KEY, response.Site, _siteCacheDuration);
        }
        catch (BillingUnavailableException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site; assuming relationship invoicing and an unknown currency");
            return null;
        }
    }

    private async Task<T> GetAsync<T>(string uri, CancellationToken cancellationToken) where T : class
        => await GetOrDefaultAsync<T>(uri, cancellationToken)
           ?? throw new BillingUnavailableException($"Maxio has no resource at '{WithoutQuery(uri)}'; check the Maxio settings.", isTransient: false);

    private Task<T?> GetOrDefaultAsync<T>(string uri, CancellationToken cancellationToken) where T : class
        => SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string uri, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body, options: _json) };
        return await SendAsync<TResponse>(request, cancellationToken)
            ?? throw new BillingUnavailableException($"Maxio has no resource at '{uri}'; check the Maxio settings.", isTransient: false);
    }

    /// <returns>The response body, or null when Maxio answers 404.</returns>
    private async Task<T?> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken) where T : class
    {
        // The query is left out of messages because references contain user names.
        var operation = $"{request.Method} {WithoutQuery(request.RequestUri!.OriginalString)}";
        try
        {
            using (request)
            using (var response = await _http.SendAsync(request, cancellationToken))
            {
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken)
                        ?? throw new JsonException("The body is null.");
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    throw new BillingRejectedException(ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken)));
                }

                throw new BillingUnavailableException($"Maxio answered {operation} with status {(int)response.StatusCode}.",
                    MaxioRetryHandler.IsTransient(response.StatusCode));
            }
        }
        catch (JsonException ex)
        {
            throw new BillingUnavailableException($"Maxio answered {operation} with an unexpected body.", isTransient: false, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingUnavailableException($"Maxio could not be reached for {operation}.", isTransient: true, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException($"Maxio timed out on {operation}.", isTransient: true, ex);
        }
    }

    /// <summary>
    /// Reads the "errors" member, which the specification defines as either a list of messages
    /// (Error-List-Response) or an object of messages by field (Customer-Error).
    /// </summary>
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product, string? currency) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        FromCents(product.PriceInCents),
        currency,
        product.Interval,
        product.IntervalUnit,
        product.RequireCreditCard == true)
    {
        SetupFee = product.InitialChargeInCents is > 0 ? FromCents(product.InitialChargeInCents.Value) : null,
        Trial = product.TrialInterval is > 0 && product.TrialIntervalUnit != null
            ? new PlanTrial(FromCents(product.TrialPriceInCents ?? 0), product.TrialInterval.Value, product.TrialIntervalUnit)
            : null
    };

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.Reference,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents is { } cents ? FromCents(cents) : null,
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit,
        subscription.State,
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.CancelAtEndOfPeriod == true,
        subscription.CreatedAt);

    private static decimal FromCents(long cents) => cents / 100m;

    private static string WithoutQuery(string uri) => uri.Split('?')[0];
}
