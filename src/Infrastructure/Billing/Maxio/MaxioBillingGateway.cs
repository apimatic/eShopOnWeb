using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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
/// Talks to Maxio Advanced Billing, following its OpenAPI specification.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int PAGE_SIZE = 200;

    // Without a payment method on file, Maxio refuses signups that use its default "automatic" collection
    // for anything with a price. "remittance" activates the subscription and bills it by invoice.
    private const string COLLECTION_METHOD = "remittance";

    private static readonly TimeSpan _currencyCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var options = GetOptions();
        var path = $"product_families/handle:{Uri.EscapeDataString(options.ProductFamilyHandle)}/products.json";

        var productsTask = GetAllPagesAsync<MaxioProductResponse>("list products", path, "include_archived=false", cancellationToken);
        var currencyTask = FindSiteCurrencyAsync(options, cancellationToken);
        await Task.WhenAll(productsTask, currencyTask);
        var currency = await currencyTask;

        return (await productsTask)
            .Select(r => r.Product)
            .OfType<MaxioProduct>()
            // Plans are only addressable by handle, which Maxio does not require products to have.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan
            {
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                Price = ToAmount(p.PriceInCents),
                Currency = currency,
                BillingInterval = p.Interval ?? 1,
                BillingIntervalUnit = p.IntervalUnit,
                SetupFee = p.InitialChargeInCents is > 0 ? ToAmount(p.InitialChargeInCents.Value) : null,
                TrialPrice = p.TrialInterval is > 0 ? ToAmount(p.TrialPriceInCents ?? 0) : null,
                TrialInterval = p.TrialInterval is > 0 ? p.TrialInterval : null,
                TrialIntervalUnit = p.TrialInterval is > 0 ? p.TrialIntervalUnit : null,
                RequiresPaymentMethod = p.RequireCreditCard ?? false
            })
            .OrderBy(p => p.Price)
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioCustomerResponse>("find customer", HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, notFoundIsNull: true, cancellationToken);
        if (response is null)
        {
            return null;
        }

        var customer = response.Customer ?? throw UnexpectedResponse("find customer");
        if (!string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase))
        {
            // Never act on (or show) someone else's billing records.
            throw UnexpectedResponse("find customer");
        }

        return ToBillingCustomer(customer);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest(
            new MaxioCreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var response = await SendAsync<MaxioCustomerResponse>("create customer", HttpMethod.Post, "customers.json",
            request, notFoundIsNull: false, cancellationToken);

        return ToBillingCustomer(response?.Customer ?? throw UnexpectedResponse("create customer"));
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        // Not /customers/{id}/subscriptions.json: that returns at most 20 records and cannot be paged.
        var subscriptions = await GetAllPagesAsync<MaxioSubscriptionResponse>("list subscriptions", "subscriptions.json",
            $"customer_id={customerId}", cancellationToken);

        return subscriptions
            .Select(r => r.Subscription)
            .OfType<MaxioSubscription>()
            .Where(s => s.Customer is null || s.Customer.Id == customerId)
            .Select(ToPlanSubscription)
            .ToList();
    }

    public async Task<PlanSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>("find subscription", HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, notFoundIsNull: true, cancellationToken);

        return response is null
            ? null
            : ToPlanSubscription(response.Subscription ?? throw UnexpectedResponse("find subscription"));
    }

    public async Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest(
            new MaxioCreateSubscription(planHandle, customerId, reference, COLLECTION_METHOD));
        var response = await SendAsync<MaxioSubscriptionResponse>("create subscription", HttpMethod.Post, "subscriptions.json",
            request, notFoundIsNull: false, cancellationToken);

        return ToPlanSubscription(response?.Subscription ?? throw UnexpectedResponse("create subscription"));
    }

    internal static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    /// <summary>Products do not state their currency; it is a property of the site.</summary>
    private async Task<string?> FindSiteCurrencyAsync(MaxioOptions options, CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-site-currency:{options.GetBaseAddress()}";
        if (_cache.TryGetValue(cacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            var response = await SendAsync<MaxioSiteResponse>("read site", HttpMethod.Get, "site.json", null, notFoundIsNull: false, cancellationToken);
            currency = response?.Site?.Currency;
        }
        catch (Exception ex) when (ex is BillingProviderException or BillingRequestRejectedException)
        {
            // Already logged. Plans are still worth showing without it.
            return null;
        }

        return currency is null ? null : _cache.Set(cacheKey, currency, _currencyCacheDuration);
    }

    private async Task<List<T>> GetAllPagesAsync<T>(string operation, string path, string query, CancellationToken cancellationToken)
    {
        var results = new List<T>();
        for (var page = 1; ; page++)
        {
            var items = await SendAsync<List<T>>(operation, HttpMethod.Get, $"{path}?{query}&page={page}&per_page={PAGE_SIZE}",
                null, notFoundIsNull: false, cancellationToken) ?? throw UnexpectedResponse(operation);
            results.AddRange(items);

            if (items.Count < PAGE_SIZE)
            {
                return results;
            }
        }
    }

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string pathAndQuery, object? body, bool notFoundIsNull, CancellationToken cancellationToken)
        where T : class
    {
        var options = GetOptions();

        using var request = new HttpRequestMessage(method, new Uri(options.GetBaseAddress(), pathAndQuery));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken);
            }

            if (response.StatusCode == HttpStatusCode.NotFound && notFoundIsNull)
            {
                return null;
            }

            throw await ToExceptionAsync(operation, response, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio could not be reached to {Operation}", operation);
            throw new BillingProviderException($"Maxio could not be reached to {operation}.", isTransient: true, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Maxio timed out trying to {Operation}", operation);
            throw new BillingProviderException($"Maxio timed out trying to {operation}.", isTransient: true, ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio returned unreadable JSON trying to {Operation}", operation);
            throw new BillingProviderException($"Maxio returned unreadable JSON trying to {operation}.", isTransient: false, ex);
        }
    }

    private async Task<Exception> ToExceptionAsync(string operation, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var requestId = response.Headers.TryGetValues("X-Request-Id", out var values) ? values.FirstOrDefault() : null;

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            _logger.LogWarning("Maxio refused to {Operation}: {Errors} (request id {RequestId})", operation, errors, requestId);

            return errors.Any(e => e.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase))
                ? new BillingReferenceTakenException(errors)
                : new BillingRequestRejectedException(errors);
        }

        // Includes 401 (bad API key) and 404 (unknown product family), which are for operators to fix.
        _logger.LogError("Maxio failed to {Operation} with status {StatusCode} (request id {RequestId})",
            operation, (int)response.StatusCode, requestId);
        return new BillingProviderException($"Maxio failed to {operation} with status {(int)response.StatusCode}.", IsTransient(response.StatusCode));
    }

    private static string[] ParseErrors(string content)
    {
        var errors = new List<string>();
        try
        {
            CollectMessages(JsonSerializer.Deserialize<MaxioErrorResponse>(content, _jsonOptions)?.Errors ?? default, errors);
        }
        catch (JsonException)
        {
            // Not a documented error body: use the fallback message.
        }

        return errors.Count > 0 ? errors.ToArray() : new[] { "The billing system rejected the request." };
    }

    private static void CollectMessages(JsonElement element, List<string> messages)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                messages.Add(element.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectMessages(item, messages);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectMessages(property.Value, messages);
                }
                break;
        }
    }

    private MaxioOptions GetOptions()
    {
        try
        {
            return _options.Value;
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Maxio is not configured correctly: {Failures}", ex.Message);
            throw new BillingProviderException("Maxio is not configured correctly.", isTransient: false, ex);
        }
    }

    private BillingProviderException UnexpectedResponse(string operation)
    {
        _logger.LogError("Maxio returned an unexpected response trying to {Operation}", operation);
        return new BillingProviderException($"Maxio returned an unexpected response trying to {operation}.", isTransient: false);
    }

    private static BillingCustomer ToBillingCustomer(MaxioCustomer customer) => new(customer.Id, customer.Reference);

    private static PlanSubscription ToPlanSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        CustomerId = subscription.Customer?.Id,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        // What the subscriber actually pays, which may differ from the product's current price.
        Price = ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
        Currency = subscription.Currency,
        BillingInterval = subscription.Product?.Interval,
        BillingIntervalUnit = subscription.Product?.IntervalUnit,
        State = subscription.State ?? "unknown",
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
        CreatedAt = subscription.CreatedAt?.ToUniversalTime(),
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
        NextAssessmentAt = subscription.NextAssessmentAt?.ToUniversalTime()
    };

    private static decimal ToAmount(long cents) => cents / 100m;
}
