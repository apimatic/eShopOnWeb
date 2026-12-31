using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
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
/// <see cref="IBillingGateway"/> on top of the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // Maxio's maximum
    private const int MaxReadAttempts = 3;

    // Invoice the shopper instead of charging a stored card: the shop does not capture cards, and
    // Maxio refuses "automatic" collection for a paid plan when no payment method is on file.
    private const string CollectionMethod = "remittance";

    private const string PlansCacheKey = "maxio-plans";
    private const string CurrencyCacheKey = "maxio-site-currency";
    private static readonly TimeSpan PlansCacheDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CurrencyCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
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
        if (_cache.TryGetValue(PlansCacheKey, out IReadOnlyList<SubscriptionPlan>? cached))
        {
            return cached!;
        }

        var products = await ReadAllPagesAsync<ProductEnvelope>(
            $"/product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle ?? string.Empty)}/products.json", cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        // Products without a handle cannot be addressed by a stable identifier, so are not offered.
        IReadOnlyList<SubscriptionPlan> plans = products
            .Select(envelope => envelope.Product)
            .Where(product => product.ArchivedAt is null && !string.IsNullOrEmpty(product.Handle))
            .Select(product => new SubscriptionPlan(
                product.Handle!,
                product.Name ?? product.Handle!,
                product.Description,
                FromCents(product.PriceInCents),
                currency,
                product.Interval,
                product.IntervalUnit ?? string.Empty))
            .ToList();

        return _cache.Set(PlansCacheKey, plans, PlansCacheDuration);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await ReadAsync<CustomerEnvelope>($"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope is null ? null : ToCustomer(envelope);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        // Maxio requires a first and last name, but eShopOnWeb accounts only have an email address.
        var request = new CreateCustomerRequest(new CreateCustomerBody(
            FirstName: subscriber.Email.Split('@')[0],
            LastName: "(eShopOnWeb)",
            Email: subscriber.Email,
            Reference: subscriber.CustomerReference));

        return ToCustomer(await CreateAsync<CreateCustomerRequest, CustomerEnvelope>("/customers.json", request, cancellationToken));
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var envelopes = await ReadAllPagesAsync<SubscriptionEnvelope>($"/customers/{customerId}/subscriptions.json", cancellationToken);
        return envelopes.Select(ToSubscription).OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await ReadAsync<SubscriptionEnvelope>($"/subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope is null ? null : ToSubscription(envelope);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        var request = new CreateSubscriptionRequest(new CreateSubscriptionBody(customerId, planHandle, reference, CollectionMethod));
        return ToSubscription(await CreateAsync<CreateSubscriptionRequest, SubscriptionEnvelope>("/subscriptions.json", request, cancellationToken));
    }

    private static BillingCustomer ToCustomer(CustomerEnvelope envelope) => new(envelope.Customer.Id, envelope.Customer.Reference);

    private static CustomerSubscription ToSubscription(SubscriptionEnvelope envelope)
    {
        var subscription = envelope.Subscription;
        return new CustomerSubscription(
            subscription.Id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            // What this subscriber pays, which can differ from the plan's current list price.
            FromCents(subscription.ProductPriceInCents),
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            subscription.State,
            subscription.NextAssessmentAt,
            subscription.CreatedAt,
            subscription.CancelAtEndOfPeriod ?? false);
    }

    private static decimal FromCents(long cents) => cents / 100m;

    /// <summary>
    /// Products carry no currency of their own; it is a property of the site. Prices are still useful
    /// without it, so failing to read it does not fail the caller.
    /// </summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CurrencyCacheKey, out string? cached))
        {
            return cached;
        }

        try
        {
            var currency = (await ReadAsync<SiteEnvelope>("/site.json", cancellationToken))?.Site.Currency;
            return currency is null ? null : _cache.Set(CurrencyCacheKey, currency, CurrencyCacheDuration);
        }
        catch (BillingUnavailableException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site's currency; listing plans without it");
            return null;
        }
    }

    private async Task<List<T>> ReadAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await ReadAsync<List<T>>($"{path}?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingUnavailableException($"Maxio has no resource at {path}. Check the {MaxioOptions.CONFIG_NAME} settings.");

            items.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return items;
            }
        }
    }

    /// <summary>GETs a resource, or null if it does not exist. Retries brief outages.</summary>
    private async Task<T?> ReadAsync<T>(string pathAndQuery, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, pathAndQuery, content: null, cancellationToken);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                if (response.IsSuccessStatusCode)
                {
                    return await DeserializeAsync<T>(response, cancellationToken);
                }

                // Not 429: Maxio asks clients to back off for minutes, longer than a shopper will wait.
                if ((int)response.StatusCode < 500 || attempt == MaxReadAttempts)
                {
                    throw await UnexpectedResponseAsync(response, cancellationToken);
                }
            }
            catch (BillingUnavailableException ex) when (ex.InnerException is HttpRequestException && attempt < MaxReadAttempts)
            {
                // Connection failure; try again.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200 * Math.Pow(2, attempt)), cancellationToken);
        }
    }

    /// <summary>
    /// POSTs a new resource. Never retried here: after a failure the outcome is unknown, and it is up
    /// to the caller to look for the resource by its reference.
    /// </summary>
    private async Task<TResponse> CreateAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken)
    {
        using var content = JsonContent.Create(body, options: JsonOptions);
        using var response = await SendAsync(HttpMethod.Post, path, content, cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return await DeserializeAsync<TResponse>(response, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            _logger.LogWarning("Maxio rejected POST {Path}: {Errors}", path, string.Join(" ", errors));
            throw new BillingRejectedException(errors);
        }

        throw await UnexpectedResponseAsync(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathAndQuery, HttpContent? content, CancellationToken cancellationToken)
    {
        string baseAddress;
        try
        {
            baseAddress = _options.GetValidatedBaseAddress();
        }
        catch (InvalidOperationException ex)
        {
            throw new BillingUnavailableException(ex.Message, ex);
        }

        using var request = new HttpRequestMessage(method, baseAddress + pathAndQuery) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X")));

        // The query string is left out of messages: it can contain the shopper's email address.
        var path = pathAndQuery.Split('?')[0];
        try
        {
            var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogDebug("Maxio answered {Method} {Path} with {StatusCode}", method, path, (int)response.StatusCode);
            return response;
        }
        catch (HttpRequestException ex)
        {
            throw new BillingUnavailableException($"Could not reach Maxio for {method} {path}.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException($"Maxio did not answer {method} {path} in time.", ex);
        }
    }

    private static async Task<T> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new JsonException("The response was empty.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new BillingUnavailableException("Maxio sent a response that could not be understood.", ex);
        }
    }

    private static async Task<BillingUnavailableException> UnexpectedResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        var hint = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? $" Check {MaxioOptions.CONFIG_NAME}:{nameof(MaxioOptions.ApiKey)}."
            : string.Empty;

        return new BillingUnavailableException(
            $"Maxio answered {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath} with {(int)response.StatusCode}. {string.Join(" ", errors)}{hint}");
    }

    /// <summary>"errors" is a list of messages for most endpoints, but an object for some.</summary>
    private static IReadOnlyCollection<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().Select(error => error.ToString()).ToList(),
                    JsonValueKind.Object => errors.EnumerateObject().Select(error => $"{error.Name}: {error.Value}").ToList(),
                    _ => new[] { errors.ToString() }
                };
            }
        }
        catch (JsonException)
        {
            // Not JSON, e.g. an HTML page from a proxy. The status code will have to do.
        }

        return Array.Empty<string>();
    }
}
