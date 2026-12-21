using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Billing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing implementation of the subscription capability.
///
/// Every remote call below is built from maxio-spec/maxio/openapi.yaml (operationId in
/// parentheses):
///   GET  site.json                        (readSite) — chooses the no-card collection method
///   GET  product_families.json            (listProductFamilies)
///   GET  products.json                    (listProducts)
///   GET  products/{product_id}/price_points.json (listProductPricePoints)
///   GET  customers/lookup.json            (readCustomerByReference)
///   POST customers.json                   (createCustomer)
///   GET  customers/{customer_id}/subscriptions.json (listCustomerSubscriptions)
///   POST subscriptions.json               (createSubscription)
/// Auth is HTTP Basic with the API key as username and literal "x" as password, per the
/// spec's BasicAuth security scheme. The base URL uses the spec's {site}.chargify.com
/// server template unless Maxio:BaseUrl overrides it.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended", "on_hold"
    };

    private readonly HttpClient _http;
    private readonly MaxioSettings _settings;
    private readonly SubscriptionGate _gate;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly string _catalogCacheKey;
    private readonly string _siteCacheKey;

    public MaxioSubscriptionBillingService(
        HttpClient http,
        IOptions<MaxioSettings> options,
        SubscriptionGate gate,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _http = http;
        _settings = options.Value;
        _gate = gate;
        _cache = cache;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio is not configured: set Maxio:ApiKey (from MAXIO_API_KEY).");
        }

        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio is not configured: set Maxio:ProductFamilyHandle (from MAXIO_DEFAULT_PRODUCT_FAMILY).");
        }

        if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            if (!Uri.TryCreate(_settings.BaseUrl, UriKind.Absolute, out var configured)
                || (configured.Scheme != Uri.UriSchemeHttps && configured.Scheme != Uri.UriSchemeHttp))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS URL.");
            }

            // Preserve any path in the override; a base URI needs a trailing slash for
            // relative operation paths to resolve underneath it.
            var baseAddress = _settings.BaseUrl.EndsWith('/') ? _settings.BaseUrl : _settings.BaseUrl + "/";
            _http.BaseAddress = new Uri(baseAddress, UriKind.Absolute);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(_settings.Subdomain)
                || _settings.Subdomain.Any(c => !char.IsLetterOrDigit(c) && c != '-'))
            {
                throw new InvalidOperationException("Maxio is not configured: set Maxio:Subdomain (from MAXIO_SITE_SUBDOMAIN).");
            }

            // x-server-configuration -> US / production -> https://{site}.chargify.com
            _http.BaseAddress = new Uri($"https://{_settings.Subdomain}.chargify.com/", UriKind.Absolute);
        }

        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _catalogCacheKey = $"maxio:plans:{_http.BaseAddress}:{_settings.ProductFamilyHandle}";
        _siteCacheKey = $"maxio:site:{_http.BaseAddress}";
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(_catalogCacheKey, out IReadOnlyList<SubscriptionPlan>? cached) && cached is not null)
        {
            return cached;
        }

        var families = await GetRequiredAsync<List<ProductFamilyEnvelope>>("product_families.json", cancellationToken);
        var family = families
            .Select(f => f.ProductFamily)
            .FirstOrDefault(f => f is not null
                && f.ArchivedAt is null
                && string.Equals(f.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase));

        if (family is null)
        {
            throw new MaxioApiException(HttpStatusCode.NotFound,
                $"The configured Maxio product family '{_settings.ProductFamilyHandle}' was not found.",
                "product_families.json");
        }

        var products = new List<MaxioProduct>();
        const int pageSize = 200;
        for (var page = 1; page <= 10; page++)
        {
            var batch = await GetRequiredAsync<List<ProductEnvelope>>(
                $"products.json?page={page}&per_page={pageSize}", cancellationToken);
            var typed = batch.Where(p => p.Product is not null).Select(p => p.Product!).ToList();
            products.AddRange(typed);
            if (typed.Count < pageSize)
            {
                break;
            }
        }

        var plans = new List<SubscriptionPlan>();
        foreach (var product in products.Where(p => p.ArchivedAt is null
                                                   && !string.IsNullOrWhiteSpace(p.Handle)
                                                   && p.ProductFamily?.Id == family.Id))
        {
            var pricePoints = await GetRequiredAsync<PricePointsEnvelope>(
                $"products/{product.Id}/price_points.json", cancellationToken);

            var point = pricePoints.PricePoints
                .Where(p => p.ArchivedAt is null)
                .FirstOrDefault(p => p.Id == product.DefaultProductPricePointId)
                ?? pricePoints.PricePoints
                    .Where(p => p.ArchivedAt is null)
                    .FirstOrDefault(p => p.Type is "default" or "catalog")
                ?? pricePoints.PricePoints.FirstOrDefault(p => p.ArchivedAt is null);

            if (point is null)
            {
                _logger.LogWarning("Skipping Maxio product {ProductHandle}: no active price point.", product.Handle);
                continue;
            }

            plans.Add(new SubscriptionPlan(
                Handle: product.Handle!,
                Name: product.Name ?? product.Handle!,
                Description: product.Description,
                ProductId: product.Id,
                PricePointId: point.Id,
                PricePointHandle: point.Handle,
                PriceInCents: point.PriceInCents != 0 ? point.PriceInCents : product.PriceInCents,
                Interval: point.Interval != 0 ? point.Interval : product.Interval,
                IntervalUnit: point.IntervalUnit ?? product.IntervalUnit ?? string.Empty,
                RequiresPaymentMethod: product.RequireCreditCard));
        }

        var result = plans
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Handle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _cache.Set(_catalogCacheKey, result, TimeSpan.FromSeconds(30));
        return result;
    }

    public async Task<SubscriptionSnapshot> SubscribeAsync(
        SubscriptionCustomer customer, string planHandle, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(customer.Reference, cancellationToken);

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new MaxioApiException(HttpStatusCode.NotFound,
                $"Subscription plan '{planHandle}' is not available in the configured product family.",
                "catalog");

        var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken);
        var expectedReference = SubscriptionReference(customer.Reference, plan.Handle);
        var existing = await FindLiveSubscriptionAsync(
            maxioCustomer.Id, plan.Handle, expectedReference, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation("Returning existing Maxio subscription {SubscriptionId} for user reference {UserReference}.",
                existing.Id, customer.Reference);
            return ToSnapshot(existing, isExisting: true);
        }

        // POST /subscriptions.json (createSubscription). customer_id + product_id +
        // product_price_point_id identify the already-resolved customer and catalog plan.
        // Card data never passes through this API. Invoice collection is used explicitly
        // because these plans do not require a payment profile: "remittance" for sites
        // with Relationship Invoicing, "invoice" for legacy Statements sites. Both are
        // values of the spec's Collection-Method enum; /site.json tells us which applies.
        var collectionMethod = await GetNoCardCollectionMethodAsync(cancellationToken);
        var request = new
        {
            subscription = new
            {
                customer_id = maxioCustomer.Id,
                product_id = plan.ProductId,
                product_price_point_id = plan.PricePointId,
                payment_collection_method = collectionMethod,
                reference = expectedReference
            }
        };

        using var response = await PostAsync("subscriptions.json", request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            // Another process may have won the create race. Prefer the surviving record
            // over surfacing a duplicate-creation error to the shopper.
            var raced = await FindLiveSubscriptionAsync(
                maxioCustomer.Id, plan.Handle, expectedReference, cancellationToken);
            if (raced is not null)
            {
                return ToSnapshot(raced, isExisting: true);
            }
        }

        await EnsureSuccessAsync(response, "subscriptions.json", cancellationToken);
        var created = await ReadJsonAsync<SubscriptionEnvelope>(response, cancellationToken);
        if (created?.Subscription is null)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway,
                "Maxio did not return a subscription after creation.", "subscriptions.json");
        }

        return ToSnapshot(created.Subscription, isExisting: false);
    }

    public async Task<IReadOnlyList<SubscriptionSnapshot>> GetSubscriptionsAsync(
        string userReference, CancellationToken cancellationToken = default)
    {
        var maxioCustomer = await GetOptionalAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(userReference)}", cancellationToken);
        if (maxioCustomer?.Customer is null)
        {
            return Array.Empty<SubscriptionSnapshot>();
        }

        var subscriptions = await GetRequiredAsync<List<SubscriptionEnvelope>>(
            $"customers/{maxioCustomer.Customer.Id}/subscriptions.json", cancellationToken);

        return subscriptions
            .Where(s => s.Subscription is not null)
            .Select(s => ToSnapshot(s.Subscription!, isExisting: true))
            .OrderByDescending(s => s.SubscriptionId)
            .ToList();
    }

    private async Task<string> GetNoCardCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(_siteCacheKey, out string? cached) && cached is not null)
        {
            return cached;
        }

        var site = await GetRequiredAsync<SiteEnvelope>("site.json", cancellationToken);
        var method = site.Site?.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
        _cache.Set(_siteCacheKey, method, TimeSpan.FromMinutes(5));
        return method;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        SubscriptionCustomer customer, CancellationToken cancellationToken)
    {
        var lookupPath = $"customers/lookup.json?reference={Uri.EscapeDataString(customer.Reference)}";
        var found = await GetOptionalAsync<CustomerEnvelope>(lookupPath, cancellationToken);
        if (found?.Customer is not null)
        {
            return found.Customer;
        }

        // Create-Customer requires first_name, last_name and email. The reference is the
        // unique key we control; Maxio rejects a second customer with the same reference.
        var request = new
        {
            customer = new
            {
                first_name = customer.FirstName,
                last_name = customer.LastName,
                email = customer.Email,
                reference = customer.Reference
            }
        };

        try
        {
            using var response = await PostAsync("customers.json", request, cancellationToken);
            await EnsureSuccessAsync(response, "customers.json", cancellationToken);
            var created = await ReadJsonAsync<CustomerEnvelope>(response, cancellationToken);
            if (created?.Customer is null)
            {
                throw new MaxioApiException(HttpStatusCode.BadGateway,
                    "Maxio did not return a customer after creation.", "customers.json");
            }

            return created.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            // Lost a race with another request for the same user: adopt the winner.
            var afterRace = await GetOptionalAsync<CustomerEnvelope>(lookupPath, cancellationToken);
            if (afterRace?.Customer is not null)
            {
                return afterRace.Customer;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription?> FindLiveSubscriptionAsync(
        int customerId, string planHandle, string expectedReference, CancellationToken cancellationToken)
    {
        var subscriptions = await GetOptionalAsync<List<SubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);
        if (subscriptions is null)
        {
            return null;
        }

        return subscriptions
            .Select(s => s.Subscription)
            .FirstOrDefault(s => s is not null
                && !string.IsNullOrWhiteSpace(s.State)
                && !TerminalStates.Contains(s.State)
                && (string.Equals(s.Reference, expectedReference, StringComparison.Ordinal)
                    || string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase)));
    }

    private static string SubscriptionReference(string userReference, string planHandle) =>
        $"eshop-subscription:v1:{userReference}:{planHandle}";

    private static SubscriptionSnapshot ToSnapshot(MaxioSubscription s, bool isExisting) => new(
        SubscriptionId: s.Id,
        Reference: s.Reference ?? string.Empty,
        State: s.State ?? string.Empty,
        PlanHandle: s.Product?.Handle,
        PlanName: s.Product?.Name ?? s.ProductPricePointName,
        PriceInCents: s.ProductPriceInCents,
        PricePointId: s.ProductPricePointId,
        NextBillingDate: s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CurrentPeriodEndsAt: s.CurrentPeriodEndsAt,
        PaymentCollectionMethod: s.PaymentCollectionMethod,
        IsExisting: isExisting);

    private async Task<T> GetRequiredAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(path, cancellationToken);
        await EnsureSuccessAsync(response, path, cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    private async Task<T?> GetOptionalAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        await EnsureSuccessAsync(response, path, cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> PostAsync(string path, object body, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(body, JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _http.PostAsync(path, content, cancellationToken);
    }

    private async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
            ?? throw new MaxioApiException(response.StatusCode,
                "Maxio returned an empty or unexpected response body.", response.RequestMessage?.RequestUri?.ToString() ?? "unknown");
    }

    private async Task EnsureSuccessAsync(
        HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var detail = ExtractError(body);
        _logger.LogWarning("Maxio request {Path} failed with status {StatusCode}: {Detail}", path, (int)response.StatusCode, detail);

        var hint = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? " Check Maxio:ApiKey."
            : string.Empty;
        throw new MaxioApiException(response.StatusCode,
            $"Maxio {(int)response.StatusCode} ({response.StatusCode}) for {path}: {detail}.{hint}", path);
    }

    private static string ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "no response body";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.String)
                {
                    return errors.GetString() ?? body;
                }

                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return string.Join("; ", errors.EnumerateArray().Select(e => e.ToString()));
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return string.Join("; ", errors.EnumerateObject()
                        .Select(p => $"{p.Name}: {p.Value.ToString()}"));
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. proxy HTML): fall through with a bounded excerpt.
        }

        return body.Length > 500 ? body[..500] + "…" : body;
    }
}
