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
/// <see cref="IBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // Sign-up is card-less, so the subscription is billed by invoice. The default "automatic"
    // collection is rejected when a balance is due and no payment method is on file.
    private const string CollectionMethod = "remittance";

    private const int PageSize = 200;
    private const int MaxReadAttempts = 3;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>Base delay between attempts to repeat a failed read.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(family))
        {
            throw NotConfigured();
        }

        var currency = await GetCurrencyAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(family.Trim())}/products.json?page={page}&per_page={PageSize}";
            var products = await GetAsync<List<ProductEnvelope>>(path, cancellationToken);
            if (products is null)
            {
                _logger.LogError("Maxio product family '{ProductFamilyHandle}' was not found.", family);
                throw new BillingUnavailableException("The configured product family was not found.");
            }

            plans.AddRange(products
                .Select(envelope => envelope.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(
                    p!.Handle!,
                    p.Name ?? p.Handle!,
                    p.Description,
                    p.PriceInCents ?? 0,
                    currency,
                    p.Interval ?? 1,
                    p.IntervalUnit ?? "month",
                    p.RequireCreditCard ?? false)));

            if (products.Count < PageSize)
            {
                return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : ToCustomer(Required(envelope.Customer), reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new CreateCustomerRequest(
            new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));

        var envelope = await PostAsync<CustomerEnvelope>("customers.json", request, cancellationToken);

        return ToCustomer(Required(envelope.Customer), customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);

        return envelopes is null
            ? Array.Empty<CustomerSubscription>()
            : envelopes.Select(e => ToSubscription(Required(e.Subscription))).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<SubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : ToSubscription(Required(envelope.Subscription));
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        var request = new CreateSubscriptionRequest(new CreateSubscription(
            subscription.PlanHandle, subscription.CustomerId, CollectionMethod, subscription.Reference));

        var envelope = await PostAsync<SubscriptionEnvelope>("subscriptions.json", request, cancellationToken);

        return ToSubscription(Required(envelope.Subscription));
    }

    // Plan prices are quoted in the site's currency, which the product resource does not carry.
    private async Task<string> GetCurrencyAsync(CancellationToken cancellationToken)
    {
        var key = $"maxio-currency:{_http.BaseAddress}";
        if (_cache.TryGetValue(key, out string? cached) && cached is not null)
        {
            return cached;
        }

        var envelope = await GetAsync<SiteEnvelope>("site.json", cancellationToken);
        var currency = envelope?.Site?.Currency
            ?? throw new BillingUnavailableException("The billing site did not report a currency.");

        _cache.Set(key, currency, TimeSpan.FromMinutes(10));
        return currency;
    }

    /// <summary>Returns null when the resource does not exist. Transient failures are retried.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
                if (attempt >= MaxReadAttempts || !IsTransient(response.StatusCode))
                {
                    return await ReadAsync<T>(response, path, cancellationToken);
                }
            }
            catch (BillingUnavailableException ex) when (ex.InnerException is HttpRequestException && attempt < MaxReadAttempts)
            {
                _logger.LogWarning("Retrying Maxio read after a transport error: {Error}", ex.InnerException.Message);
            }

            await Task.Delay(RetryDelay * attempt, cancellationToken);
        }
    }

    // Writes are never repeated here: after a failure the caller reads back by reference.
    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
        return await ReadAsync<T>(response, path, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        if (_http.BaseAddress is null || string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw NotConfigured();
        }

        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey.Trim()}:X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _json);
        }

        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError("Maxio {Method} {Path} failed: {Error}", method, Redact(path), ex.Message);
            throw new BillingUnavailableException("The billing service could not be reached.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Method} {Path} timed out.", method, Redact(path));
            throw new BillingUnavailableException("The billing service did not respond in time.", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, string path, CancellationToken cancellationToken) where T : class
    {
        if (response.IsSuccessStatusCode)
        {
            try
            {
                return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken)
                    ?? throw new BillingUnavailableException("The billing service returned an empty response.");
            }
            catch (JsonException ex)
            {
                _logger.LogError("Maxio {Path} returned an unreadable response: {Error}", Redact(path), ex.Message);
                throw new BillingUnavailableException("The billing service returned an unreadable response.", ex);
            }
        }

        var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        _logger.LogWarning("Maxio {Path} returned {StatusCode}: {Errors}",
            Redact(path), (int)response.StatusCode, string.Join(" ", errors));

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            throw new BillingRejectedException(errors);
        }

        throw new BillingUnavailableException($"The billing service returned status {(int)response.StatusCode}.");
    }

    // "errors" is usually an array of strings, but some endpoints return a string or a map.
    internal static IReadOnlyList<string> ParseErrors(string body)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                Collect(errors, messages);
            }
        }
        catch (JsonException)
        {
            // Non-JSON error bodies (e.g. "HTTP Basic: Access denied.") carry nothing to surface.
        }
        return messages;

        static void Collect(JsonElement element, List<string> into)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    into.Add(element.GetString()!);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Collect(item, into);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject()) Collect(property.Value, into);
                    break;
            }
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    // Query strings hold customer references, which contain the user's email address.
    private static string Redact(string path) => path.Split('?')[0];

    private BillingUnavailableException NotConfigured()
    {
        _logger.LogError(
            "Maxio billing is not configured. Set Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (or Maxio:BaseUrl).");
        return new BillingUnavailableException("Subscription billing is not configured.");
    }

    private static T Required<T>(T? value) where T : class =>
        value ?? throw new BillingUnavailableException("The billing service returned an incomplete response.");

    private static BillingCustomer ToCustomer(MaxioCustomer customer, string reference) =>
        new(customer.Id, customer.Reference ?? reference);

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        CustomerId = subscription.Customer?.Id ?? 0,
        Reference = subscription.Reference,
        State = subscription.State ?? string.Empty,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CanceledAt = subscription.CanceledAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };
}
