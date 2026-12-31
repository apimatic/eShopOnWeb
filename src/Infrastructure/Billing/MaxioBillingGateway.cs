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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// <see cref="IBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200;
    private const int MAX_LOGGED_BODY_LENGTH = 1000;
    private const string CURRENCY_CACHE_KEY = "maxio-site-currency";

    // Shoppers have no card on file, so Maxio must invoice them. Under "automatic" collection it rejects the signup,
    // even for products that do not require a payment method.
    private const string PAYMENT_COLLECTION_METHOD = "remittance";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var envelopes = await GetAsync<List<ProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PAGE_SIZE}", cancellationToken);
            if (envelopes is null)
            {
                _logger.LogError("Maxio has no product family with handle '{ProductFamilyHandle}'. Check the {Setting} setting.",
                    _settings.ProductFamilyHandle, $"{MaxioSettings.CONFIG_NAME}:{nameof(MaxioSettings.ProductFamilyHandle)}");
                throw new BillingUnavailableException();
            }

            products.AddRange(envelopes.Select(e => e.Product).OfType<MaxioProduct>());
            if (envelopes.Count < PAGE_SIZE)
            {
                break;
            }
        }

        var currency = await GetSiteCurrencyAsync(cancellationToken);
        return products
            .Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null)
            .Select(p => ToPlan(p, currency))
            .OrderBy(p => p.Price)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<long?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}", cancellationToken);
        return envelope?.Customer?.Id;
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var request = new CreateCustomerEnvelope(
            new CreateCustomer(subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference));
        var envelope = await PostAsync<CreateCustomerEnvelope, CustomerEnvelope>("customers.json", request, cancellationToken);
        return envelope.Customer?.Id ?? throw UnexpectedResponse("customers.json");
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return (envelopes ?? new List<SubscriptionEnvelope>())
            .Select(e => e.Subscription)
            .OfType<MaxioSubscription>()
            .Select(ToSubscription)
            .ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string subscriptionReference,
        CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<SubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(subscriptionReference)}", cancellationToken);
        return envelope?.Subscription is { } subscription ? ToSubscription(subscription) : null;
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string subscriptionReference, CancellationToken cancellationToken = default)
    {
        var request = new CreateSubscriptionEnvelope(
            new CreateSubscription(planHandle, customerId, subscriptionReference, PAYMENT_COLLECTION_METHOD));
        var envelope = await PostAsync<CreateSubscriptionEnvelope, SubscriptionEnvelope>("subscriptions.json", request,
            cancellationToken);
        return envelope.Subscription is { } subscription
            ? ToSubscription(subscription)
            : throw UnexpectedResponse("subscriptions.json");
    }

    /// <summary>
    /// Products carry no currency of their own; they are priced in the site's. It is cosmetic here, so a failure to read it
    /// must not take the plan list down.
    /// </summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CURRENCY_CACHE_KEY, out string? cached))
        {
            return cached;
        }

        try
        {
            var currency = (await GetAsync<SiteEnvelope>("site.json", cancellationToken))?.Site?.Currency;
            if (currency is not null)
            {
                _cache.Set(CURRENCY_CACHE_KEY, currency, TimeSpan.FromHours(1));
            }
            return currency;
        }
        catch (BillingException)
        {
            return null;
        }
    }

    /// <returns>The deserialized body, or null if Maxio answered 404.</returns>
    private Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, path), cancellationToken);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: _jsonOptions) };
        return await SendAsync<TResponse>(request, cancellationToken) ?? throw UnexpectedResponse(path);
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken) where T : class
    {
        // Query strings hold customer references, which contain email addresses: keep them out of the logs.
        var operation = $"{request.Method} {request.RequestUri!.OriginalString.Split('?')[0]}";
        try
        {
            using (request)
            using (var response = await _httpClient.SendAsync(request, cancellationToken))
            {
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                        ?? throw UnexpectedResponse(operation);
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                body = body.Length > MAX_LOGGED_BODY_LENGTH ? body[..MAX_LOGGED_BODY_LENGTH] : body;
                if (response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
                {
                    _logger.LogWarning("Maxio rejected {Operation} with {StatusCode}: {Body}", operation,
                        (int)response.StatusCode, body);
                    throw new BillingRejectedException();
                }

                _logger.LogError("Maxio failed {Operation} with {StatusCode}: {Body}", operation, (int)response.StatusCode, body);
                throw new BillingUnavailableException();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException ||
            (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio could not be reached, or gave an unreadable response, for {Operation}", operation);
            throw new BillingUnavailableException(ex);
        }
    }

    private BillingUnavailableException UnexpectedResponse(string operation)
    {
        _logger.LogError("Maxio gave a response without the expected content for {Operation}", operation);
        return new BillingUnavailableException();
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product, string? currency) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
        Price = FromCents(product.PriceInCents),
        Currency = currency,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        SetupFee = FromCents(product.InitialChargeInCents),
        TrialPrice = FromCents(product.TrialPriceInCents),
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialInterval is null ? null : product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard ?? false
    };

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State ?? "unknown",
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        // The subscription keeps the price it was sold at, which can differ from the product's current price.
        Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CreatedAt = subscription.CreatedAt?.ToUniversalTime(),
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
        NextAssessmentAt = subscription.NextAssessmentAt?.ToUniversalTime(),
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };

    private static decimal FromCents(long cents) => cents / 100m;

    private static decimal? FromCents(long? cents) => cents / 100m;
}
