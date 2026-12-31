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
/// Talks to the Maxio Advanced Billing API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // The most Maxio returns per page.

    // Plans are sold without capturing a card. Maxio's default method, "automatic", refuses such signups because it
    // has nothing to charge; "remittance" invoices the customer instead.
    private const string PaymentCollectionMethod = "remittance";

    private static readonly TimeSpan[] _readRetryDelays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1) };
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var products = await GetAllPagesAsync<MaxioProductResponse>($"product_families/handle:{family}/products.json", "product family products", cancellationToken)
            ?? throw new BillingConfigurationException($"The product family set in {MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)} does not exist on the billing site.");
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Select(p => p.Product)
            .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle)) // Without a handle a plan cannot be addressed.
            .Select(p => new SubscriptionPlan
            {
                Handle = p!.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
                Price = ToAmount(p.PriceInCents),
                Currency = currency,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit,
                SetupFee = p.InitialChargeInCents is > 0 ? ToAmount(p.InitialChargeInCents.Value) : null,
                TrialPrice = p.TrialInterval is > 0 ? ToAmount(p.TrialPriceInCents ?? 0) : null,
                TrialInterval = p.TrialInterval is > 0 ? p.TrialInterval : null,
                TrialIntervalUnit = p.TrialInterval is > 0 ? p.TrialIntervalUnit : null,
                RequiresPaymentMethod = p.RequireCreditCard ?? false
            })
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<MaxioCustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", "customer lookup", cancellationToken);
        return response is null ? null : ToCustomer(response);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest(
            new MaxioNewCustomer(subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference), NewUniquenessToken());
        return ToCustomer(await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerResponse>("customers.json", request, "customer creation", cancellationToken));
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var responses = await GetAllPagesAsync<MaxioSubscriptionResponse>($"customers/{customerId}/subscriptions.json", "customer subscriptions", cancellationToken);
        return responses?.Select(ToSubscription).ToList() ?? new List<PlanSubscription>();
    }

    public async Task<PlanSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<MaxioSubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", "subscription lookup", cancellationToken);
        return response is null ? null : ToSubscription(response);
    }

    public async Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest(
            new MaxioNewSubscription(planHandle, customerId, reference, PaymentCollectionMethod), NewUniquenessToken());
        return ToSubscription(await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionResponse>("subscriptions.json", request, "subscription creation", cancellationToken));
    }

    /// <summary>
    /// Products are priced in the site's currency but do not say which one that is. Plans are still useful without
    /// it, so failing to read it is not an error.
    /// </summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-site-currency:{_httpClient.BaseAddress}";
        if (_cache.TryGetValue(cacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            currency = (await GetAsync<MaxioSiteResponse>("site.json", "site", cancellationToken))?.Site?.Currency;
        }
        catch (Exception ex) when (ex is BillingUnavailableException or BillingConfigurationException)
        {
            _logger.LogWarning(ex, "Could not read the billing site's currency.");
        }

        if (currency is not null)
        {
            _cache.Set(cacheKey, currency, TimeSpan.FromHours(1));
        }
        return currency;
    }

    private async Task<List<T>?> GetAllPagesAsync<T>(string path, string operation, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<T>>($"{path}?page={page}&per_page={PageSize}", operation, cancellationToken);
            if (batch is null)
            {
                return page == 1 ? null : items;
            }

            items.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return items;
            }
        }
    }

    /// <returns>Null when Maxio answers 404.</returns>
    private async Task<T?> GetAsync<T>(string uri, string operation, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await SendAsync(request, operation, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
                if ((int)response.StatusCode is >= 400 and < 500 and not (401 or 403 or 429))
                {
                    // Maxio blocks a whole account or site with a 422, so on a read this is not about the caller's input.
                    throw new BillingConfigurationException($"Maxio refused {operation} with HTTP {(int)response.StatusCode}: {await ReadErrorsAsync(response, cancellationToken)}");
                }
                EnsureSuccess(response, operation);
                return await ReadAsync<T>(response, operation, cancellationToken);
            }
            catch (BillingUnavailableException ex) when (ex.OutcomeUnknown && ex.InnerException is not OperationCanceledException && attempt < _readRetryDelays.Length)
            {
                await Task.Delay(_readRetryDelays[attempt], cancellationToken);
            }
        }
    }

    /// <summary>
    /// Never retries: whether a failed creation took effect is for the caller to find out.
    /// </summary>
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string uri, TRequest body, string operation, CancellationToken cancellationToken) where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body, options: _json) };
        using var response = await SendAsync(request, operation, cancellationToken);
        if (response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest)
        {
            var errors = await ReadErrorsAsync(response, cancellationToken);
            _logger.LogWarning("Maxio rejected {Operation}: {Errors}", operation, errors);
            throw new BillingRejectedException(errors);
        }
        EnsureSuccess(response, operation);
        return await ReadAsync<TResponse>(response, operation, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string operation, CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio could not be reached for {Operation}.", operation);
            throw new BillingUnavailableException($"Maxio could not be reached for {operation}.", outcomeUnknown: true, ex);
        }
    }

    private void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var message = $"Maxio answered {operation} with HTTP {(int)response.StatusCode}.";
        _logger.LogWarning("Maxio answered {Operation} with HTTP {StatusCode}.", operation, (int)response.StatusCode);
        throw response.StatusCode switch
        {
            HttpStatusCode.TooManyRequests => new BillingUnavailableException(message, outcomeUnknown: false),
            // A conflict means the uniqueness token was seen before, but not how that earlier request ended.
            HttpStatusCode.Conflict or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError => new BillingUnavailableException(message, outcomeUnknown: true),
            _ => new BillingConfigurationException(message)
        };
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, string operation, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken) ?? throw new JsonException("The response was empty.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw Unusable(operation, ex);
        }
    }

    /// <summary>
    /// Maxio reports errors as a list of messages, or for some customer errors as messages keyed by field.
    /// </summary>
    private static async Task<string> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(_json, cancellationToken);
            if (document?.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("errors", out var errors))
            {
                var messages = errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()),
                    JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}"),
                    _ => new[] { errors.ToString() }
                };
                var text = string.Join(" ", messages.Where(m => m.Length > 0));
                if (text.Length > 0)
                {
                    return text;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Not every error has a JSON body.
        }
        return "The billing system rejected the request.";
    }

    private static BillingCustomer ToCustomer(MaxioCustomerResponse response)
    {
        var customer = response.Customer ?? throw Unusable("customer");
        return new BillingCustomer(customer.Id, customer.Reference);
    }

    private static PlanSubscription ToSubscription(MaxioSubscriptionResponse response)
    {
        var subscription = response.Subscription ?? throw Unusable("subscription");
        return new PlanSubscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            // What this subscriber pays, which can differ from the plan's current price.
            Price = ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            State = subscription.State ?? throw Unusable("subscription"),
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            CreatedAt = subscription.CreatedAt,
            NextAssessmentAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt
        };
    }

    private static BillingUnavailableException Unusable(string operation, Exception? innerException = null) =>
        new($"Maxio sent an unusable response for {operation}.", outcomeUnknown: true, innerException);

    private static decimal ToAmount(long cents) => cents / 100m;

    // One per request. It must not be derived from the request: Maxio remembers a token for an hour even when the
    // request failed, so a shopper could not try again once the cause was fixed.
    private static string NewUniquenessToken() => Guid.NewGuid().ToString();
}
