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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private const int ReadAttempts = 3;
    private const string SiteCacheKey = "maxio:site";

    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LongestInlineRetryDelay = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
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

    public string CatalogHandle => _options.ProductFamilyHandle ?? string.Empty;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var site = await GetSiteAsync(cancellationToken);
        var family = Uri.EscapeDataString(CatalogHandle);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await GetAsync<List<MaxioProductEnvelope>>(
                    $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingNotConfiguredException(
                    $"Product family '{CatalogHandle}' (Maxio:ProductFamilyHandle) does not exist on the Maxio site.");

            plans.AddRange(products
                .Select(e => e.Product)
                .OfType<MaxioProduct>()
                // A product without a handle cannot be referred to, so it cannot be offered.
                .Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null)
                .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                    site.Currency, p.Interval, p.IntervalUnit ?? "month", p.RequireCreditCard)));

            if (products.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelope = await GetAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope?.Customer?.Id;
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new MaxioCreateCustomerRequest(
            new MaxioNewCustomer(subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference),
            NewUniquenessToken());

        var envelope = await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerEnvelope>("customers.json", request, cancellationToken);
        return envelope.Customer?.Id ?? throw UnexpectedResponse(outcomeUnknown: true);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelopes = await GetAsync<List<MaxioSubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken) ?? throw UnexpectedResponse(outcomeUnknown: false);

        return envelopes.Select(e => e.Subscription).OfType<MaxioSubscription>().Select(ToSubscription).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelope = await GetAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope?.Subscription is null ? null : ToSubscription(envelope.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var site = await GetSiteAsync(cancellationToken);

        // The shop captures no card, so renewals are invoiced instead of charged automatically. The name of
        // that collection method depends on the site's invoicing architecture.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var request = new MaxioCreateSubscriptionRequest(
            new MaxioNewSubscription(planHandle, customerId, reference, collectionMethod),
            NewUniquenessToken());

        var envelope = await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionEnvelope>(
            "subscriptions.json", request, cancellationToken);
        return ToSubscription(envelope.Subscription ?? throw UnexpectedResponse(outcomeUnknown: true));
    }

    private static CustomerSubscription ToSubscription(MaxioSubscription s)
    {
        var subscription = new CustomerSubscription(
            s.Id,
            s.Customer?.Id ?? 0,
            s.Reference,
            s.Product?.Handle,
            s.Product?.Name,
            s.Product?.ProductFamily?.Handle,
            s.State ?? "unknown",
            s.ProductPriceInCents,
            s.Currency,
            s.Product?.Interval ?? 0,
            s.Product?.IntervalUnit ?? "month",
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CurrentPeriodEndsAt,
            s.CreatedAt);

        // Nothing more will be billed on an ended subscription, whatever dates it still carries.
        return subscription.IsEnded ? subscription with { NextBillingAt = null } : subscription;
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"{SiteCacheKey}:{_httpClient.BaseAddress}";
        if (_cache.TryGetValue(cacheKey, out MaxioSite? cached) && cached != null)
        {
            return cached;
        }

        var envelope = await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken);
        var site = envelope?.Site ?? throw UnexpectedResponse(outcomeUnknown: false);
        _cache.Set(cacheKey, site, SiteCacheDuration);
        return site;
    }

    private void EnsureConfigured()
    {
        var problems = _options.Validate();
        if (problems.Count > 0)
        {
            throw new BillingNotConfiguredException(string.Join(" ", problems));
        }
    }

    /// <summary>
    /// Sends a GET, retrying transient failures (reads are safe to repeat). Returns null on 404.
    /// </summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Get, path);
                using var response = await SendAsync(request, cancellationToken);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                await EnsureSuccessAsync(response, request, cancellationToken);
                return await ReadAsync<T>(response, outcomeUnknown: false, cancellationToken);
            }
            catch (BillingUnavailableException ex) when (attempt < ReadAttempts && (ex.RetryAfter ?? TimeSpan.Zero) <= LongestInlineRetryDelay)
            {
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(250 * attempt * attempt);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Sends a POST exactly once. Callers recover from an unknown outcome by looking the record up.
    /// </summary>
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        using var request = CreateRequest(HttpMethod.Post, path);
        request.Content = JsonContent.Create(body, options: Json);
        using var response = await SendAsync(request, cancellationToken);

        await EnsureSuccessAsync(response, request, cancellationToken);
        return await ReadAsync<TResponse>(response, outcomeUnknown: true, cancellationToken);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        // API key as the user name and "x" as the password.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isWrite = request.Method != HttpMethod.Get;
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} failed to connect.", request.Method, PathForLog(request));
            throw new BillingUnavailableException("The billing system could not be reached.", isWrite, innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} timed out.", request.Method, PathForLog(request));
            throw new BillingUnavailableException("The billing system did not respond in time.", isWrite, innerException: ex);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        var errors = await ReadErrorsAsync(response, cancellationToken);
        _logger.LogWarning("Maxio {Method} {Path} returned {Status}: {Errors}",
            request.Method, PathForLog(request), status, string.Join(" ", errors));

        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                throw new BillingNotConfiguredException($"Maxio refused the API credentials (HTTP {status}).");
            case HttpStatusCode.UnprocessableEntity:
                throw new BillingRejectedException(errors,
                    errors.Any(e => e.StartsWith("Reference", StringComparison.OrdinalIgnoreCase)
                                    && e.Contains("taken", StringComparison.OrdinalIgnoreCase)));
            case HttpStatusCode.Conflict:
                // Duplicate submission: the first copy arrived, but what became of it is not reported.
                throw new BillingUnavailableException("The billing system is already processing this request.", outcomeUnknown: true);
            case HttpStatusCode.TooManyRequests:
                throw new BillingUnavailableException("The billing system is busy. Please try again later.",
                    retryAfter: response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
            default:
                if (status >= 500)
                {
                    throw new BillingUnavailableException($"The billing system failed (HTTP {status}).",
                        outcomeUnknown: request.Method != HttpMethod.Get);
                }
                throw new BillingNotConfiguredException($"Maxio returned an unexpected HTTP {status}.");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, bool outcomeUnknown,
        CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw UnexpectedResponse(outcomeUnknown);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException)
        {
            throw UnexpectedResponse(outcomeUnknown, ex);
        }
    }

    /// <summary>Errors come either as a list of messages or as an object of field to message.</summary>
    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                _ => new List<string> { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static BillingUnavailableException UnexpectedResponse(bool outcomeUnknown, Exception? innerException = null) =>
        new("The billing system sent an unexpected response.", outcomeUnknown, innerException: innerException);

    private static string NewUniquenessToken() => Guid.NewGuid().ToString();

    // Query strings carry customer references (e-mail addresses), so they are left out of logs.
    private static string PathForLog(HttpRequestMessage request) =>
        request.RequestUri is { IsAbsoluteUri: true } uri ? uri.AbsolutePath : request.RequestUri?.OriginalString.Split('?')[0] ?? "";
}
