using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Talks to the Maxio Advanced Billing REST API. Expects an <see cref="HttpClient"/> that already
/// carries the base address and credentials.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // The most Maxio returns per page.
    private const int PAGE_SIZE = 200;

    // Bills by invoice. The alternative, "automatic", charges a stored card, and Maxio refuses
    // such a signup when there is none.
    private const string PAYMENT_COLLECTION_METHOD = "remittance";

    // Maxio requires a last name, which eShopOnWeb does not collect.
    private const string PLACEHOLDER_LAST_NAME = "Shopper";

    private static readonly TimeSpan _currencyCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var familyHandle = Uri.EscapeDataString(_settings.ProductFamilyHandle!);
        for (var page = 1; ; page++)
        {
            var responses = await GetAsync<List<MaxioProductResponse>>(
                $"product_families/handle:{familyHandle}/products.json?page={page}&per_page={PAGE_SIZE}", cancellationToken)
                ?? throw new BillingConfigurationException($"Maxio has no product family with handle '{_settings.ProductFamilyHandle}'.");

            products.AddRange(responses.Select(r => r.Product));
            if (responses.Count < PAGE_SIZE)
            {
                break;
            }
        }

        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, ToAmount(p.PriceInCents), currency, p.Interval, p.IntervalUnit, p.RequireCreditCard))
            .ToList();
    }

    public async Task<long?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioCustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}", cancellationToken);
        return response?.Customer.Id;
    }

    public async Task<long> CreateCustomerAsync(string customerReference, Shopper shopper, CancellationToken cancellationToken)
    {
        var customer = new MaxioCreateCustomer(shopper.UserName.Split('@')[0], PLACEHOLDER_LAST_NAME, shopper.Email, customerReference);
        var response = await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerResponse>("customers.json", new(customer), cancellationToken);
        return response.Customer.Id;
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        // Maxio does not page this endpoint. A 404 means the customer was deleted in the meantime.
        var responses = await GetAsync<List<MaxioSubscriptionResponse>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return responses is null
            ? Array.Empty<BillingSubscription>()
            : responses.Select(r => ToBillingSubscription(r.Subscription)).ToList();
    }

    public async Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(subscriptionReference)}", cancellationToken);
        return response is null ? null : ToBillingSubscription(response.Subscription);
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference, CancellationToken cancellationToken)
    {
        var subscription = new MaxioCreateSubscription(customerId, planHandle, subscriptionReference, PAYMENT_COLLECTION_METHOD);
        var response = await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionResponse>("subscriptions.json", new(subscription), cancellationToken);
        return ToBillingSubscription(response.Subscription);
    }

    /// <summary>
    /// Products carry no currency of their own; they are priced in the site's. Plans can still be sold
    /// without knowing it, so failing to read it is not fatal.
    /// </summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-site-currency-{_httpClient.BaseAddress}";
        if (_cache.TryGetValue(cacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            currency = (await GetAsync<MaxioSiteResponse>("site.json", cancellationToken))?.Site.Currency;
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Could not read the currency of the Maxio site.");
        }

        return currency is null ? null : _cache.Set(cacheKey, currency, _currencyCacheDuration);
    }

    /// <returns>The response, or null when Maxio answers 404.</returns>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadAsync<T>(request, response, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: _jsonOptions) };
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw new BillingRejectedException(await ReadErrorsAsync(response, cancellationToken));
        }

        return await ReadAsync<TResponse>(request, response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingUnavailableException($"Could not reach Maxio for {Describe(request)}.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException($"Maxio did not answer {Describe(request)} in time.", ex);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpRequestMessage request, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new BillingConfigurationException($"Maxio refused the configured credentials with status {(int)response.StatusCode} for {Describe(request)}.");
        }

        if (!response.IsSuccessStatusCode)
        {
            var errors = await ReadErrorsAsync(response, cancellationToken);
            throw new BillingUnavailableException($"Maxio answered {Describe(request)} with status {(int)response.StatusCode}: {errors}");
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                ?? throw new BillingUnavailableException($"Maxio answered {Describe(request)} with an empty document.");
        }
        catch (JsonException ex)
        {
            throw new BillingUnavailableException($"Maxio answered {Describe(request)} with unexpected content.", ex);
        }
    }

    /// <summary>
    /// Maxio reports errors as {"errors": [...]}, or keyed by field as {"errors": {"field": ...}}.
    /// </summary>
    private static async Task<string> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const string noDetails = "The billing system gave no details.";
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return noDetails;
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => string.Join(" ", errors.EnumerateArray().Select(e => e.ToString())),
                JsonValueKind.Object => string.Join(" ", errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}")),
                _ => errors.ToString()
            };
        }
        catch (JsonException)
        {
            return noDetails;
        }
    }

    /// <summary>
    /// Leaves out the query string, which can contain the shopper's user name.
    /// </summary>
    private static string Describe(HttpRequestMessage request)
    {
        var path = request.RequestUri!.IsAbsoluteUri ? request.RequestUri.AbsolutePath : request.RequestUri.OriginalString.Split('?')[0];
        return $"{request.Method} {path}";
    }

    private static BillingSubscription ToBillingSubscription(MaxioSubscription subscription)
    {
        return new BillingSubscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            Price = subscription.ProductPriceInCents is { } priceInCents ? ToAmount(priceInCents) : null,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static decimal ToAmount(long cents) => cents / 100m;
}
