using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// Talks to the Maxio Advanced Billing API as described by maxio-spec/maxio/openapi.yaml.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // The largest page the API serves.
    private const int PAGE_SIZE = 200;

    // Bill by invoice. With "automatic", signups for which no payment method is on file are rejected.
    private const string COLLECTION_METHOD = "remittance";

    // Required by the API, but not something eShopOnWeb knows about its users.
    private const string PLACEHOLDER_LAST_NAME = "(eShopOnWeb)";

    private const string CURRENCY_CACHE_KEY = "maxio-site-currency";
    private static readonly TimeSpan _currencyCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions _jsonOptions = new()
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
        var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle!)}/products.json";
        var products = await GetAllPagesAsync<ProductResponse>("listProductsForProductFamily", path, cancellationToken)
            ?? throw new BillingConfigurationException($"Maxio has no product family with handle '{_options.ProductFamilyHandle}'.");

        var currency = await GetSiteCurrencyAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();
        foreach (var product in products.Select(p => p.Product).Where(p => p.ArchivedAt is null))
        {
            if (string.IsNullOrEmpty(product.Handle))
            {
                _logger.LogWarning("Not offering Maxio product '{ProductName}' because it has no handle", product.Name);
                continue;
            }

            plans.Add(new SubscriptionPlan
            {
                Handle = product.Handle,
                Name = product.Name ?? product.Handle,
                Description = product.Description,
                PriceInCents = product.PriceInCents ?? throw UnexpectedResponse("a product without a price"),
                Currency = currency,
                Interval = product.Interval ?? 1,
                IntervalUnit = product.IntervalUnit,
                SetupFeeInCents = product.InitialChargeInCents,
                TrialPriceInCents = product.TrialPriceInCents,
                TrialInterval = product.TrialInterval,
                TrialIntervalUnit = product.TrialIntervalUnit,
                RequiresPaymentMethod = product.RequireCreditCard ?? false
            });
        }
        return plans;
    }

    public async Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<CustomerResponse>("readCustomerByReference",
            $"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}", cancellationToken);

        return response?.Customer.Id;
    }

    public async Task<long> CreateCustomerAsync(string customerReference, Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var firstName = subscriber.UserName.Split('@')[0];
        var request = new CreateCustomerRequest(new CreateCustomer(firstName, PLACEHOLDER_LAST_NAME, subscriber.Email, customerReference));

        var response = await PostAsync<CreateCustomerRequest, CustomerResponse>("createCustomer", "customers.json", request, cancellationToken);

        return response.Customer.Id;
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        // Not /customers/{id}/subscriptions.json: that returns no more than 20 and, going by the spec, cannot be paged.
        var responses = await GetAllPagesAsync<SubscriptionResponse>("listSubscriptions",
                $"subscriptions.json?customer_id={customerId}", cancellationToken)
            ?? throw UnexpectedResponse("no subscription list");

        return responses.Select(r => ToPlanSubscription(r.Subscription)).OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<PlanSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<SubscriptionResponse>("findSubscription",
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(subscriptionReference)}", cancellationToken);

        return response is null ? null : ToPlanSubscription(response.Subscription);
    }

    public async Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference, CancellationToken cancellationToken = default)
    {
        var request = new CreateSubscriptionRequest(new CreateSubscription(planHandle, customerId, subscriptionReference, COLLECTION_METHOD));

        var response = await PostAsync<CreateSubscriptionRequest, SubscriptionResponse>("createSubscription", "subscriptions.json", request, cancellationToken);

        return ToPlanSubscription(response.Subscription);
    }

    private static PlanSubscription ToPlanSubscription(Subscription subscription)
    {
        return new PlanSubscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            // What this customer pays, which can differ from the plan's current price.
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            CreatedAt = subscription.CreatedAt
        };
    }

    /// <summary>Products do not state a currency; their prices are in the currency of the site.</summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CURRENCY_CACHE_KEY, out string? currency))
        {
            return currency;
        }

        try
        {
            currency = (await GetAsync<SiteResponse>("readSite", "site.json", cancellationToken))?.Site.Currency;
        }
        catch (Exception ex) when (ex is BillingUnavailableException or BillingRequestRejectedException)
        {
            _logger.LogWarning(ex, "Could not determine the currency of the Maxio site; listing plans without it");
        }

        return currency is null ? null : _cache.Set(CURRENCY_CACHE_KEY, currency, _currencyCacheDuration);
    }

    /// <returns>The items of all pages, or null when the collection does not exist.</returns>
    private async Task<List<T>?> GetAllPagesAsync<T>(string operation, string path, CancellationToken cancellationToken)
    {
        var separator = path.Contains('?') ? '&' : '?';
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var pageItems = await GetAsync<List<T>>(operation, $"{path}{separator}page={page}&per_page={PAGE_SIZE}", cancellationToken);
            if (pageItems is null)
            {
                return null;
            }

            items.AddRange(pageItems);
            if (pageItems.Count < PAGE_SIZE)
            {
                return items;
            }
        }
    }

    /// <returns>The requested resource, or null when it does not exist.</returns>
    private async Task<T?> GetAsync<T>(string operation, string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync<T>(operation, request, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string operation, string path, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: _jsonOptions) };
        return await SendAsync<TResponse>(operation, request, cancellationToken)
            ?? throw UnexpectedResponse($"404 for {operation}");
    }

    private async Task<T?> SendAsync<T>(string operation, HttpRequestMessage request, CancellationToken cancellationToken) where T : class
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);

            // Deliberately leaves out the URL and bodies, which contain personal data.
            _logger.LogInformation("Maxio {Operation} returned {StatusCode} in {ElapsedMilliseconds} ms",
                operation, (int)response.StatusCode, stopwatch.ElapsedMilliseconds);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                    ?? throw UnexpectedResponse($"an empty body for {operation}");
            }

            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    return null;
                case HttpStatusCode.UnprocessableEntity:
                    throw new BillingRequestRejectedException(ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken)));
                case HttpStatusCode.Unauthorized:
                case HttpStatusCode.Forbidden:
                    throw new BillingConfigurationException(
                        $"Maxio denied access with status {(int)response.StatusCode}. Check '{MaxioOptions.CONFIG_NAME}:{nameof(MaxioOptions.ApiKey)}' and the configured site.");
                default:
                    throw UnexpectedResponse($"status {(int)response.StatusCode} for {operation}");
            }
        }
        catch (HttpRequestException ex)
        {
            throw new BillingUnavailableException($"Maxio could not be reached for {operation}.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException($"Maxio did not answer {operation} within {_httpClient.Timeout.TotalSeconds} seconds.", ex);
        }
        catch (JsonException ex)
        {
            throw new BillingUnavailableException($"Maxio returned an unreadable body for {operation}.", ex);
        }
    }

    private static BillingUnavailableException UnexpectedResponse(string description) => new($"Maxio unexpectedly returned {description}.");

    /// <summary>
    /// Reads the "errors" member of an error response, which depending on the operation is a list of messages
    /// (Error-List-Response) or an object with a message per field (Customer-Error).
    /// </summary>
    private static IReadOnlyCollection<string> ParseErrors(string body)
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
                JsonValueKind.Array => errors.EnumerateArray().Select(error => error.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(error => $"{error.Name}: {error.Value}").ToList(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}
