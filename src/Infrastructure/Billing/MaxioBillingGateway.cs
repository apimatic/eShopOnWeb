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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Talks to the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200;
    private const string SITE_CACHE_KEY = "maxio-site";
    private const string PLANS_CACHE_KEY = "maxio-plans";
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan _plansCacheDuration = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(PLANS_CACHE_KEY, out IReadOnlyList<SubscriptionPlan>? cached))
        {
            return cached!;
        }

        var site = await GetSiteAsync(cancellationToken);
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle);
        var products = await GetAllPagesAsync<MaxioProductResponse>($"product_families/handle:{family}/products.json",
            "list plans", cancellationToken);

        var plans = products
            .Select(p => p.Product)
            .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
            .Select(p => ToPlan(p!, site))
            .OrderBy(p => p.Price)
            .ToList();

        return _cache.Set<IReadOnlyList<SubscriptionPlan>>(PLANS_CACHE_KEY, plans, _plansCacheDuration);
    }

    public async Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken = default)
    {
        // Read live rather than from the cached list, because the shopper is about to be billed for it.
        var response = await FindAsync<MaxioProductResponse>($"products/handle/{Uri.EscapeDataString(planHandle)}.json",
            "find plan", cancellationToken);

        var product = response?.Product;
        var isOffered = product is { ArchivedAt: null } && !string.IsNullOrEmpty(product.Handle)
            && string.Equals(product.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase);

        return isOffered ? ToPlan(product!, await GetSiteAsync(cancellationToken)) : null;
    }

    public async Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        var response = await FindAsync<MaxioCustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}",
            "find customer", cancellationToken);

        return response?.Customer?.Id;
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        // Maxio requires both names, but eShopOnWeb does not collect them.
        var request = new MaxioCreateCustomerRequest(new MaxioCreateCustomer(
            FirstName: subscriber.Email.Split('@')[0],
            LastName: "(eShopOnWeb)",
            Email: subscriber.Email,
            Reference: subscriber.CustomerReference));

        var response = await CreateAsync<MaxioCustomerResponse>("customers.json", request, "create customer", cancellationToken);
        return response.Customer?.Id ?? throw UnusableResponse("create customer", isWrite: true);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var responses = await GetAllPagesAsync<MaxioSubscriptionResponse>($"customers/{customerId}/subscriptions.json",
            "list subscriptions", cancellationToken);

        return responses.Where(r => r.Subscription is not null).Select(r => ToSubscription(r.Subscription!)).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken = default)
    {
        // No card is captured, so Maxio must invoice the customer: automatic collection is refused without one.
        // The name of that collection method depends on the site's invoicing architecture.
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

        var request = new MaxioCreateSubscriptionRequest(
            new MaxioCreateSubscription(customerId, planHandle, subscriptionReference, collectionMethod));

        var response = await CreateAsync<MaxioSubscriptionResponse>("subscriptions.json", request, "create subscription", cancellationToken);
        return response.Subscription is null
            ? throw UnusableResponse("create subscription", isWrite: true)
            : ToSubscription(response.Subscription);
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SITE_CACHE_KEY, out MaxioSite? cached))
        {
            return cached!;
        }

        var response = await FindAsync<MaxioSiteResponse>("site.json", "read site", cancellationToken);
        var site = response?.Site ?? throw UnusableResponse("read site", isWrite: false);
        return _cache.Set(SITE_CACHE_KEY, site, _siteCacheDuration);
    }

    private async Task<List<T>> GetAllPagesAsync<T>(string path, string operation, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await FindAsync<List<T>>($"{path}?page={page}&per_page={PAGE_SIZE}", operation, cancellationToken)
                ?? throw new BillingProviderException($"Maxio could not {operation}: not found.");

            items.AddRange(batch);
            if (batch.Count < PAGE_SIZE)
            {
                return items;
            }
        }
    }

    /// <returns>The resource, or null when Maxio answers 404.</returns>
    private async Task<T?> FindAsync<T>(string path, string operation, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync<T>(request, operation, cancellationToken);
    }

    private async Task<T> CreateAsync<T>(string path, object body, string operation, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions)
        };

        return await SendAsync<T>(request, operation, cancellationToken)
            ?? throw new BillingProviderException($"Maxio could not {operation}: not found.");
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request, string operation, CancellationToken cancellationToken) where T : class
    {
        var isWrite = request.Method != HttpMethod.Get;
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await ToExceptionAsync(response, operation, isWrite, cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                ?? throw UnusableResponse(operation, isWrite);
        }
        catch (JsonException ex)
        {
            throw UnusableResponse(operation, isWrite, ex);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio could not be reached to {Operation}", operation);
            throw new BillingProviderException($"Maxio could not be reached to {operation}.", ex)
            {
                IsTransient = true,
                IsOutcomeUnknown = isWrite
            };
        }
    }

    private async Task<Exception> ToExceptionAsync(HttpResponseMessage response, string operation, bool isWrite,
        CancellationToken cancellationToken)
    {
        var statusCode = (int)response.StatusCode;
        var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        _logger.LogWarning("Maxio answered {StatusCode} to {Operation}: {Errors}", statusCode, operation, errors);

        if (isWrite && response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return new BillingRequestRejectedException($"Maxio refused to {operation}: {errors}")
            {
                // Maxio has no error codes; this matches "Reference: must be unique - that value has been taken."
                IsDuplicateReference = errors.Contains("reference", StringComparison.OrdinalIgnoreCase)
                    && errors.Contains("unique", StringComparison.OrdinalIgnoreCase)
            };
        }

        var isServerFailure = statusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout;
        return new BillingProviderException($"Maxio answered {statusCode} to {operation}.")
        {
            IsTransient = isServerFailure || response.StatusCode == HttpStatusCode.TooManyRequests,
            IsOutcomeUnknown = isServerFailure && isWrite
        };
    }

    /// <summary>
    /// Flattens the error body, whose "errors" may be a list of messages or an object keyed by field.
    /// </summary>
    private static string ReadErrors(string body)
    {
        const int maxLength = 500;
        var text = body;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                text = errors.ValueKind switch
                {
                    JsonValueKind.Array => string.Join("; ", errors.EnumerateArray().Select(e => e.ToString())),
                    JsonValueKind.Object => string.Join("; ", errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}")),
                    _ => errors.ToString()
                };
            }
        }
        catch (JsonException)
        {
            // Not JSON, for example an HTML error page from a proxy: report it as is.
        }

        return text.Length <= maxLength ? text : text[..maxLength];
    }

    private static BillingProviderException UnusableResponse(string operation, bool isWrite, Exception? innerException = null) =>
        new($"Maxio sent an unusable response to {operation}.", innerException) { IsOutcomeUnknown = isWrite };

    private static SubscriptionPlan ToPlan(MaxioProduct product, MaxioSite site) =>
        new(product.Handle!,
            product.Name ?? product.Handle!,
            product.Description,
            ToAmount(product.PriceInCents),
            site.Currency ?? string.Empty,
            product.Interval,
            product.IntervalUnit ?? string.Empty)
        {
            SetupFee = product.InitialChargeInCents is > 0 ? ToAmount(product.InitialChargeInCents.Value) : null,
            TrialPrice = product.TrialPriceInCents is null || product.TrialInterval is null ? null : ToAmount(product.TrialPriceInCents.Value),
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialInterval is null ? null : product.TrialIntervalUnit,
            RequiresPaymentMethod = product.RequireCreditCard ?? false
        };

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) =>
        new(subscription.Id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            // The subscribed price, which can differ from the plan's current price if that changed since signup.
            ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            subscription.State ?? "unknown",
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.CancelAtEndOfPeriod ?? false);

    private static decimal ToAmount(long cents) => cents / 100m;
}
