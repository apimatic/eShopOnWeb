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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing HTTP API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200;
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioSettings> settings, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;

        if (_settings.IsConfigured)
        {
            _http.BaseAddress = _settings.GetBaseAddress();
            // Maxio uses HTTP Basic authentication with the API key as user name and "x" as password.
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x")));
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var site = await GetSiteAsync(cancellationToken);
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PAGE_SIZE}", cancellationToken);
            if (batch is null)
            {
                _logger.LogError("Maxio has no product family with the handle configured in {Section}:{Key}.",
                    MaxioSettings.CONFIG_NAME, nameof(MaxioSettings.ProductFamilyHandle));
                throw Misconfigured();
            }

            products.AddRange(batch.Select(envelope => envelope.Product));
            if (batch.Count < PAGE_SIZE) break;
        }

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.Ordinal)
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                site.Currency ?? string.Empty, p.Interval, p.IntervalUnit ?? string.Empty, p.RequireCreditCard ?? false))
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var found = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return found is null ? null : new BillingCustomer(found.Customer.Id, found.Customer.Reference ?? reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var request = new CreateCustomerRequest(new CreateCustomer(
            subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference));

        var created = await PostAsync<CreateCustomerRequest, CustomerEnvelope>("customers.json", request, cancellationToken);

        return new BillingCustomer(created.Customer.Id, created.Customer.Reference ?? subscriber.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var subscriptions = await GetAsync<List<SubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw new BillingException(BillingError.Unavailable, "The billing customer could not be read.");

        return subscriptions.Select(envelope => ToModel(envelope.Subscription)).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string deduplicationToken, CancellationToken cancellationToken = default)
    {
        // No card is collected, so the customer is invoiced. Sites that predate Relationship Invoicing
        // call that collection method "invoice" instead of "remittance".
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

        var request = new CreateSubscriptionRequest(
            new CreateSubscription(planHandle, customerId, collectionMethod), deduplicationToken);

        var created = await PostAsync<CreateSubscriptionRequest, SubscriptionEnvelope>(
            "subscriptions.json", request, cancellationToken);

        return ToModel(created.Subscription);
    }

    private static CustomerSubscription ToModel(MaxioSubscription s)
    {
        var model = new CustomerSubscription(
            s.Id,
            s.Product?.Handle ?? string.Empty,
            s.Product?.Name ?? string.Empty,
            s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
            s.Currency ?? string.Empty,
            s.Product?.Interval ?? 0,
            s.Product?.IntervalUnit ?? string.Empty,
            s.State ?? string.Empty,
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CurrentPeriodEndsAt,
            s.CreatedAt,
            s.CancelAtEndOfPeriod ?? false,
            s.PaymentCollectionMethod);

        return model.HasEnded ? model with { NextBillingAt = null } : model;
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();

        var cacheKey = $"maxio-site:{_http.BaseAddress}";
        if (_cache.TryGetValue(cacheKey, out MaxioSite? site) && site is not null) return site;

        site = (await GetAsync<SiteEnvelope>("site.json", cancellationToken))?.Site;
        if (site is null)
        {
            _logger.LogError("Maxio site not found. Check {Section}:{Subdomain} or {Section}:{BaseUrl}.",
                MaxioSettings.CONFIG_NAME, nameof(MaxioSettings.Subdomain),
                MaxioSettings.CONFIG_NAME, nameof(MaxioSettings.BaseUrl));
            throw Misconfigured();
        }

        return _cache.Set(cacheKey, site, _siteCacheDuration);
    }

    /// <returns>Null when Maxio answers 404.</returns>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync<T>(request, notFoundIsNull: true, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body,
        CancellationToken cancellationToken) where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: _json)
        };
        return (await SendAsync<TResponse>(request, notFoundIsNull: false, cancellationToken))!;
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request, bool notFoundIsNull,
        CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();
        var path = request.RequestUri!.OriginalString.Split('?')[0]; // Query strings carry user references.

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken)
                    ?? throw new JsonException("Empty response.");
            }

            if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound) return null;

            throw await ToExceptionAsync(request.Method, path, response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio call {Method} {Path} failed.", request.Method, path);
            throw new BillingException(BillingError.Unavailable,
                "The billing service is not responding. Please try again shortly.", ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpMethod method, string path, HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = ReadErrors(body);
        _logger.LogWarning("Maxio call {Method} {Path} returned {Status}: {Errors}",
            method, path, (int)response.StatusCode, errors);

        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                _logger.LogError("Maxio refused the credentials. Check {Section}:{Key} and the site it belongs to.",
                    MaxioSettings.CONFIG_NAME, nameof(MaxioSettings.ApiKey));
                return Misconfigured();
            case HttpStatusCode.Conflict:
                return new BillingException(BillingError.Conflict, "The billing service already received this request.");
            case HttpStatusCode.UnprocessableEntity:
                return new BillingException(BillingError.Rejected,
                    errors.Length > 0 ? $"The billing service rejected the request: {errors}" : "The billing service rejected the request.");
            case HttpStatusCode.TooManyRequests:
                return new BillingException(BillingError.RateLimited, "The billing service is busy. Please try again shortly.");
            default:
                return new BillingException(BillingError.Unavailable, "The billing service failed. Please try again shortly.");
        }
    }

    /// <summary>Maxio reports errors as a list of strings or as an object keyed by resource or field.</summary>
    private static string ReadErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return string.Empty;
            }

            return string.Join("; ", Flatten(errors, null));
        }
        catch (JsonException)
        {
            return string.Empty;
        }

        static IEnumerable<string> Flatten(JsonElement element, string? field) => element.ValueKind switch
        {
            JsonValueKind.String => new[] { field is null ? element.GetString()! : $"{field}: {element.GetString()}" },
            JsonValueKind.Array => element.EnumerateArray().SelectMany(item => Flatten(item, field)),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Flatten(p.Value, p.Name)),
            _ => Enumerable.Empty<string>()
        };
    }

    private void EnsureConfigured()
    {
        if (_settings.IsConfigured) return;

        _logger.LogError("Subscription billing is not configured. Set {Section}:ApiKey, {Section}:ProductFamilyHandle "
            + "and either {Section}:Subdomain or {Section}:BaseUrl.",
            MaxioSettings.CONFIG_NAME, MaxioSettings.CONFIG_NAME, MaxioSettings.CONFIG_NAME, MaxioSettings.CONFIG_NAME);
        throw Misconfigured();
    }

    private static BillingException Misconfigured()
        => new(BillingError.Misconfigured, "Subscription billing is not available.");
}
